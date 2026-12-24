namespace Gheychi.Core.Services;

public static class SearchTextHelper
{
    /// <summary>
    /// Returns the query plus Persian/Arabic spelling and digit variants, so "علی" typed with an
    /// Arabic keyboard still finds text stored with Persian letters (and the other way round).
    /// </summary>
    public static IReadOnlyList<string> BuildVariants(string? text)
    {
        var clean = text?.Trim();
        if (string.IsNullOrEmpty(clean))
            return [];

        var variants = new List<string> { clean };
        AddIfNew(variants, MapChars(clean, toPersian: true));
        AddIfNew(variants, MapChars(clean, toPersian: false));
        AddIfNew(variants, ToAsciiDigits(clean));
        return variants;
    }

    public static bool ContainsAny(string? haystack, IReadOnlyList<string> needles)
    {
        if (string.IsNullOrEmpty(haystack))
            return false;

        foreach (var needle in needles)
        {
            if (haystack.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public const int NoTitleMatch = int.MaxValue;

    /// <summary>
    /// How well a conversation title matches the query, lower is better:
    /// 0 equals, 1 starts with, 2 a word starts with, 3 contains anywhere, <see cref="NoTitleMatch"/> otherwise.
    /// </summary>
    public static int TitleRank(string? title, IReadOnlyList<string> needles)
    {
        if (string.IsNullOrWhiteSpace(title))
            return NoTitleMatch;

        var best = NoTitleMatch;
        foreach (var needle in needles)
        {
            var index = title.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                continue;

            int rank;
            if (title.Length == needle.Length)
                rank = 0;
            else if (index == 0)
                rank = 1;
            else if (!char.IsLetterOrDigit(title[index - 1]) || WordStartsLater(title, needle, index))
                rank = 2;
            else
                rank = 3;

            best = Math.Min(best, rank);
        }

        return best;
    }

    // The first hit can be mid-word while a later hit starts a word ("Ana" in "Banana Ana").
    private static bool WordStartsLater(string title, string needle, int firstIndex)
    {
        var index = firstIndex;
        while ((index = title.IndexOf(needle, index + 1, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            if (!char.IsLetterOrDigit(title[index - 1]))
                return true;
        }

        return false;
    }

    private static void AddIfNew(List<string> list, string value)
    {
        if (value.Length > 0 && !list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }

    public static string ToAsciiDigits(string text)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c is >= '۰' and <= '۹')
                chars[i] = (char)('0' + (c - '۰'));
            else if (c is >= '٠' and <= '٩')
                chars[i] = (char)('0' + (c - '٠'));
        }
        return new string(chars);
    }

    private static string MapChars(string text, bool toPersian)
    {
        var chars = text.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            switch (c)
            {
                case 'ي' or 'ى' when toPersian: chars[i] = 'ی'; break;
                case 'ی' when !toPersian: chars[i] = 'ي'; break;
                case 'ك' when toPersian: chars[i] = 'ک'; break;
                case 'ک' when !toPersian: chars[i] = 'ك'; break;
                case >= '٠' and <= '٩' when toPersian: chars[i] = (char)('۰' + (c - '٠')); break;
                case >= '۰' and <= '۹' when !toPersian: chars[i] = (char)('٠' + (c - '۰')); break;
                case >= '0' and <= '9' when toPersian: chars[i] = (char)('۰' + (c - '0')); break;
            }
        }
        return new string(chars);
    }

    /// <summary>Whether two neighbouring Arabic-script letters are written joined, so a cut between them needs a joiner.</summary>
    public static bool LettersConnect(char left, char right) =>
        IsArabicLetter(left) && IsArabicLetter(right) && right is not ('\u0621' or '\u0674') && !EndsJoin(left);

    private static bool IsArabicLetter(char c) => c is >= '\u0620' and <= '\u06FF' && char.IsLetter(c);

    // Letters that never connect to the one after them, such as alef, dal, reh and waw.
    private static bool EndsJoin(char c) => c is (>= '\u0621' and <= '\u0625') or '\u0627' or '\u0629'
        or (>= '\u062F' and <= '\u0632') or '\u0648' or (>= '\u0671' and <= '\u0677') or (>= '\u0688' and <= '\u0699')
        or '\u06C0' or (>= '\u06C3' and <= '\u06CB') or '\u06CD' or '\u06CF' or '\u06D2' or '\u06D3' or '\u06D5'
        or '\u06EE' or '\u06EF';
}
