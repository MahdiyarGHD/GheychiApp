using System.Text.RegularExpressions;

namespace Gheychi.Core.Services;

public static partial class PhoneNumberNormalizer
{
    [GeneratedRegex(@"[a-zA-Z\u0600-\u06FF]")]
    private static partial Regex LetterRegex();

    [GeneratedRegex(@"[^0-9]")]
    private static partial Regex NonDigitRegex();

    // Persian and Arabic-Indic digits sit inside the Arabic block the letter check covers, so a number saved with
    // them ("۰۹۱۲...", common in Persian address books) passed for a sender name and never matched its SMS address.
    public static bool IsAlphanumeric(string address) =>
        LetterRegex().IsMatch(SearchTextHelper.ToAsciiDigits(address)) && !GroupConversation.IsGroup(address);

    // Each of the methods below also takes the address of a group, and its answer is never that of one member.

    public static string ToLookupKey(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return string.Empty;

        if (GroupConversation.IsGroup(address))
            return GroupConversation.AddressOf(GroupConversation.People(address).Select(ToLookupKey).Order(StringComparer.Ordinal));

        if (IsAlphanumeric(address))
            return address.Trim();

        var digits = NonDigitRegex().Replace(SearchTextHelper.ToAsciiDigits(address), string.Empty);
        return digits.Length > 10 ? digits[^10..] : digits;
    }

    /// <summary>
    /// The <see cref="ToLookupKey"/> of a number picked out of a message, to find it among the contacts; null when it
    /// cannot be anyone's phone number: too short or too long (a code, a card number), or not only a number (an amount
    /// with thousands separators, words around it).
    /// </summary>
    public static string? ToContactKey(string text)
    {
        var trimmed = SearchTextHelper.ToAsciiDigits(text.Trim());
        if (!PhoneShapeRegex().IsMatch(trimmed))
            return null;

        var digits = NonDigitRegex().Replace(trimmed, string.Empty);
        return digits.Length is >= MinContactDigits and <= MaxContactDigits ? ToLookupKey(digits) : null;
    }

    private const int MinContactDigits = 7;
    private const int MaxContactDigits = 15;

    [GeneratedRegex(@"^\+?\(?[0-9][0-9 ()\-. ]*$")]
    private static partial Regex PhoneShapeRegex();

    public static string FormatDisplay(string address)
    {
        if (GroupConversation.IsGroup(address))
            return GroupConversation.Title(address, _ => null);

        if (string.IsNullOrWhiteSpace(address) || IsAlphanumeric(address))
            return address ?? string.Empty;

        var digits = NonDigitRegex().Replace(SearchTextHelper.ToAsciiDigits(address), string.Empty);
        if (digits.StartsWith("98") && digits.Length == 12)
            digits = digits[2..];
        else if (digits.StartsWith("0") && digits.Length == 11)
            digits = digits[1..];

        if (digits.Length == 10 && digits.StartsWith("9"))
            return $"+98 {digits[..3]} {digits.Substring(3, 3)} {digits[6..]}";

        return address;
    }

    /// <summary>
    /// Strips the separators <see cref="FormatDisplay"/> adds ("+98 912 000 0001" -> "+989120000001").
    /// The telephony provider treats an address that still contains spaces as a different
    /// recipient, which files the sent message in a new thread instead of the open one.
    /// </summary>
    public static string ToSendAddress(string address)
    {
        if (GroupConversation.IsGroup(address))
            return GroupConversation.AddressOf(GroupConversation.People(address).Select(ToSendAddress));

        if (string.IsNullOrWhiteSpace(address) || IsAlphanumeric(address))
            return address?.Trim() ?? string.Empty;

        var trimmed = SearchTextHelper.ToAsciiDigits(address.Trim());
        var digits = NonDigitRegex().Replace(trimmed, string.Empty);
        return trimmed.StartsWith('+') ? "+" + digits : digits;
    }
}
