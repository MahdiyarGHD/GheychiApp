namespace Gheychi.Core.Services;

/// <summary>Splits search results into the chats found by name and the ones found by their messages. A chat found both ways is in both.</summary>
public static class SearchSections
{
    public const int CollapsedChats = 5;

    public static (IReadOnlyList<T> Shown, int Total, IReadOnlyList<T> Messages) Split<T>(
        IReadOnlyList<T> results, Func<T, bool> matchesName, Func<T, bool> matchesMessage, bool showAll)
    {
        var chats = results.Where(matchesName).ToList();
        IReadOnlyList<T> shown = showAll ? chats : chats.Take(CollapsedChats).ToList();
        return (shown, chats.Count, results.Where(matchesMessage).ToList());
    }
}
