namespace Gheychi.Core.Mms;

/// <summary>What the carrier of one SIM allows. The defaults are Android's.</summary>
/// <param name="MaxTextBytes">-1 when the carrier names no limit for the text.</param>
/// <param name="NotifyThroughLocation">Answers about a received message go to the address it came from.</param>
public sealed record MmsLimits(
    bool Enabled = true,
    int MaxMessageBytes = 300 * 1024,
    int MaxRecipients = int.MaxValue,
    int MaxTextBytes = -1,
    int MaxSubjectChars = 40,
    bool NotifyThroughLocation = false);
