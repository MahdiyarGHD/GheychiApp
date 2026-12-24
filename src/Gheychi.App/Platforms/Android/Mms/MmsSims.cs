using Android.Content;
using Android.Telephony;
using Gheychi.Core.Mms;
using Gheychi.Core.Models;
using Gheychi.Core.Services;

namespace Gheychi.App.Platforms.Android.Mms;

/// <summary>What multimedia messages need to know about the SIMs, all of it without READ_PHONE_STATE. Off the main thread.</summary>
internal static class MmsSims
{
    private const string LearntNumberKey = "mms_own_number_";

    public static bool IsActive(int subId)
    {
        if (subId < 0)
            return false;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            return SubscriptionManager.GetSlotIndex(subId) >= 0;

        // Without an answer the message is tried: refusing would leave every message on such a phone undownloaded.
        var sims = InPhone();
        return sims.Count == 0 || sims.Any(sim => sim.SubId == subId);
    }

    /// <summary>The SIM of a message Android named none for: the only one in the phone; -1 when there are more.</summary>
    public static int OnlyOne() => InPhone() is [var sim] ? sim.SubId : -1;

    /// <summary>The SIM to try after <paramref name="lastTried"/> for a message nobody named one for; -1 without a SIM.</summary>
    public static int Next(int lastTried) => MmsTransfer.NextSim(InPhone().Select(sim => sim.SubId).ToList(), lastTried);

    /// <summary>
    /// False as well when the phone cannot say: the same call AOSP's Messaging decides by, and Android's own answer in it for a
    /// SIM it does not find.
    /// </summary>
    public static bool IsRoaming(Context context, int subId) =>
        context.GetSystemService(Context.TelephonySubscriptionService) is SubscriptionManager manager && manager.IsNetworkRoaming(subId);

    /// <summary>
    /// The phone's own numbers, to leave them out of a group. A SIM often does not hold its number; then it is what
    /// <see cref="LearnOwnNumber"/> found.
    /// </summary>
    public static IReadOnlyCollection<string> OwnNumbers(Context context, int subId, IReadOnlyCollection<string> to, IReadOnlyCollection<string> cc)
    {
        return to.Count + cc.Count <= 1 ? [] : OwnNumbers(context, subId);
    }

    /// <param name="subId">A SIM that may not be in the phone any more; -1 for none.</param>
    public static IReadOnlyCollection<string> OwnNumbers(Context context, int subId = -1) =>
        InPhone().Select(sim => sim.SubId).Append(subId).Distinct()
            .Select(id => NumberOf(context, id) ?? LearntOf(id).Number)
            .OfType<string>()
            .ToList();

    /// <summary>A message that just arrived for one person alone tells the SIM's number, see <see cref="LearntNumber"/>.</summary>
    public static void LearnOwnNumber(Context context, int subId, string? sender, IReadOnlyList<string> to, IReadOnlyList<string> cc)
    {
        if (subId < 0 || sender is null || to is not [var addressed] || cc.Count > 0
            || PhoneNumberNormalizer.ToContactKey(addressed) is null || NumberOf(context, subId) is not null)
            return;

        var known = LearntOf(subId);
        var learnt = known.With(addressed, sender);
        if (learnt != known)
            Preferences.Default.Set(LearntNumberKey + subId, learnt.ToSetting());
    }

    private static LearntNumber LearntOf(int subId) => LearntNumber.FromSetting(Preferences.Default.Get<string?>(LearntNumberKey + subId, null));

    private static string? NumberOf(Context context, int subId)
    {
        try
        {
#pragma warning disable CA1422
            // Its replacement needs a permission the app does not have; this one is content with READ_SMS.
            var number = subId < 0 ? null : (context.GetSystemService(Context.TelephonyService) as TelephonyManager)?.CreateForSubscriptionId(subId)?.Line1Number;
#pragma warning restore CA1422
            return number is not null && PhoneNumberNormalizer.ToContactKey(number) is not null ? number : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IReadOnlyList<SimCardInfo> InPhone()
    {
        try
        {
            return IPlatformApplication.Current?.Services.GetService<ISmsService>()?.GetActiveSimsAsync().GetAwaiter().GetResult() ?? [];
        }
        catch (Exception)
        {
            return [];
        }
    }
}
