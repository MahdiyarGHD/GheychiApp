using System.Globalization;

namespace Gheychi.Core.Services;

/// <summary>
/// A conversation with several people. Wherever a conversation has one address, a group has all of them in one string, separated by
/// <c>;</c>: code that only knows single numbers finds none in it, and never takes one member for the whole group.
/// </summary>
public static class GroupConversation
{
    private const char Separator = ';';

    /// <summary>False for a sender whose name has the separator in it.</summary>
    public static bool IsGroup(string? address) =>
        address?.Contains(Separator) == true && People(address) is { Count: > 1 } people
        && people.All(person => person.Contains('@') || !PhoneNumberNormalizer.IsAlphanumeric(person));

    public static IReadOnlyList<string> People(string address) =>
        address.Split(Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string AddressOf(IEnumerable<string> people) => string.Join(Separator, people);

    /// <summary>
    /// The address of a stored conversation: of its one person, or of the group. The phone's own number is no member of it, though
    /// Android stores it as one when it did not know it.
    /// </summary>
    /// <param name="recipients">Whom Android stored it with; at least one.</param>
    /// <param name="ownNumbers">As far as known.</param>
    public static string AddressOf(IReadOnlyList<string> recipients, IReadOnlyCollection<string> ownNumbers)
    {
        if (recipients.Count == 1)
            return recipients[0];

        var people = new List<string>();
        foreach (var recipient in recipients)
        {
            if (!string.IsNullOrWhiteSpace(recipient) && !ownNumbers.Any(own => IsSamePerson(own, recipient)) && !people.Exists(p => IsSamePerson(p, recipient)))
                people.Add(recipient);
        }

        return people.Count > 0 ? AddressOf(people) : recipients[0];
    }

    /// <summary>Everyone's name, those in the address book first; a number for whoever has none.</summary>
    public static string Title(string address, Func<string, string?> nameOf)
    {
        var people = People(address).Select(person => (Number: person, Name: nameOf(person))).ToList();
        var names = people.Where(p => !string.IsNullOrWhiteSpace(p.Name)).Select(p => p.Name!)
            // Without a direction of its own a number among Persian names comes out backwards; its spaces are no place for a new line.
            .Concat(people.Where(p => string.IsNullOrWhiteSpace(p.Name)).Select(p => $"\u2066{PhoneNumberNormalizer.FormatDisplay(p.Number).Replace(' ', '\u00A0')}\u2069"));
        return string.Join(CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft ? "\u060C " : ", ", names);
    }

    /// <summary>The <see cref="Title"/> for a group that has someone of the address book in it; null for a group of strangers.</summary>
    public static string? KnownTitle(string address, Func<string, string?> nameOf) =>
        People(address).Any(person => !string.IsNullOrWhiteSpace(nameOf(person))) ? Title(address, nameOf) : null;

    /// <summary>Whether a received message is shown with its sender's name: it is when the message before it is not from them.</summary>
    /// <param name="before">The sender of the message before it; null for one the user sent, or for none.</param>
    public static bool StartsRun(string? before, string? sender) =>
        !string.IsNullOrEmpty(sender) && (string.IsNullOrEmpty(before) || !IsSamePerson(before, sender));

    public static bool HasSamePeople(IReadOnlyCollection<string> some, IReadOnlyCollection<string> others) =>
        some.All(a => others.Any(b => IsSamePerson(a, b))) && others.All(b => some.Any(a => IsSamePerson(a, b)));

    /// <summary>Two numbers with their countries can end alike and be two people.</summary>
    public static bool IsSamePerson(string a, string b) =>
        a == b || (!(a.StartsWith('+') && b.StartsWith('+')) && PhoneNumberNormalizer.ToLookupKey(a) == PhoneNumberNormalizer.ToLookupKey(b));
}
