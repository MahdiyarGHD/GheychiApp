using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Media;
using Gheychi.Core.Models;
using Gheychi.Core.Services;
using Gheychi.App.Services;
using Gheychi.App.Theming;

namespace Gheychi.App.ViewModels;

/// <summary>One piece of a search-result snippet: the matched text is bold and highlighted, the rest plain.</summary>
public sealed record SnippetRun(string Text, bool IsMatch, IBrush Foreground);

/// <summary>A person on Search's frequent row.</summary>
public sealed class FrequentContactItem
{
    private (IBrush Background, IBrush Foreground)? _colors;

    public required FrequentContact Contact { get; init; }
    public string FirstName => Contact.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? Contact.Name;
    public string Initials => ThreadItem.GenerateInitials(Contact.Name);
    public string PhotoAddress => Contact.Address;
    private (IBrush Background, IBrush Foreground) Colors => _colors ??= AvatarPalette.For(Contact.Address, Contact.Name);
    public IBrush AvatarBgColor => Colors.Background;
    public IBrush AvatarTextColor => Colors.Foreground;
}

public sealed class RecentSearchItem
{
    public string Query { get; set; } = string.Empty;

    public RecentSearchItem() { }

    public RecentSearchItem(string query)
    {
        Query = query;
    }
}

public sealed class FilterPillItem : INotifyPropertyChanged
{
    private string _title = string.Empty;
    public string Title
    {
        get => _title;
        set => SetField(ref _title, value);
    }

    public string QueryPrefix { get; set; } = string.Empty;
    public SearchFilterKind FilterKind { get; set; } = SearchFilterKind.None;
    public int? SimSlot { get; set; }
    public string IconSource { get; set; } = string.Empty;
    public IBrush IconTint { get; set; } = Palette.Brush("#FF808080");

    private bool _isVisible = true;
    public bool IsVisible
    {
        get => _isVisible;
        set => SetField(ref _isVisible, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public enum CategoryFilterKind
{
    All,
    Unread,
    Starred,
    Known,
    Unknown,
    Sim
}

public sealed class CategoryTabItem : INotifyPropertyChanged
{
    private string _title = string.Empty;
    public string Title
    {
        get => _title;
        set => SetField(ref _title, value);
    }

    private int _count;
    public int Count
    {
        get => _count;
        set
        {
            if (SetField(ref _count, value))
            {
                OnPropertyChanged(nameof(CountText));
            }
        }
    }

    public string CountText => Count.ToString();

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetField(ref _isSelected, value))
            {
                OnPropertyChanged(nameof(BackgroundColor));
                OnPropertyChanged(nameof(TextColor));
                OnPropertyChanged(nameof(BadgeBgColor));
                OnPropertyChanged(nameof(BadgeTextColor));
                OnPropertyChanged(nameof(FontFamily));
            }
        }
    }

    public CategoryFilterKind Kind { get; set; } = CategoryFilterKind.All;
    public int? SimSlot { get; set; }
    public bool ShowBadge { get; set; }

    private static readonly IBrush SelectedBackground = Palette.Accent(AccentRole.Text);
    private static readonly IBrush NormalBackground = Palette.Pick("#ECE1D3", "#202021");
    private static readonly IBrush SelectedText = Palette.Pick("#FFFFFFFF", "#121212");
    private static readonly IBrush NormalText = Palette.Pick("#595C61", "#DFE0E1");
    private static readonly IBrush SelectedBadgeBackground = Palette.Pick("#33FFFFFF", "#33000000");
    private static readonly IBrush NormalBadgeBackground = Palette.Pick("#1F000000", "#33FFFFFF");

    public IBrush BackgroundColor => IsSelected ? SelectedBackground : NormalBackground;

    public IBrush TextColor => IsSelected ? SelectedText : NormalText;

    public IBrush BadgeBgColor => IsSelected ? SelectedBadgeBackground : NormalBadgeBackground;

    public IBrush BadgeTextColor => TextColor;

    public FontFamily FontFamily => IsSelected ? AppFonts.Bold : AppFonts.Regular;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}

public sealed class SearchResultItem
{
    internal static readonly IBrush NameBrush = Palette.Pick("#2E3032", "#E8EAED");
    private static readonly IBrush TimeUnreadBrush = Palette.Accent(AccentRole.Text);
    private static readonly IBrush TimeBrush = Palette.Pick("#74787D", "#8A8F98");
    private static readonly IBrush MatchBgBrush = Palette.Pick("#ECE1D3", "#332E27");
    private static readonly IBrush MatchTextBrush = Palette.Pick("#665E53", "#DED3C5");

    // Same as the search results card background, so the chip reads as cut out of the avatar.
    private static readonly IBrush RingBrush = Palette.Pick("#FFFFFF", "#1E1F22");

    private static string? _spamTag;
    private static string? _archivedTag;
    private static string? _matchesFormat;

    public long ThreadId { get; init; }
    public long MessageId { get; init; }
    public string Address { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Initials { get; init; } = string.Empty;
    public bool HasNoInitials => Initials.Length == 0;
    public string? PhotoAddress => IsKnown ? Address : null;
    public int SubId { get; init; }
    public int SimSlot { get; init; } = 1;
    public string SimSlotText => SimSlot.ToString();
    public bool ShowSimBadge { get; init; }
    public IBrush SimBadgeBgColor => ChatMessage.SimTintBackground(SimSlot);
    public IBrush SimBadgeTextColor => ChatMessage.SimTintText(SimSlot);
    public string Time { get; init; } = string.Empty;
    public bool IsUnread { get; init; }
    public bool IsStarred { get; init; }
    public bool IsKnown { get; init; }
    public bool MatchesName { get; init; }
    public int TotalMatches { get; init; } = 1;
    public bool HasMultipleMatches => TotalMatches > 1;
    public string MatchCountText => TotalMatches.ToString();
    public string MatchCountDescription =>
        string.Format((_matchesFormat ??= Localization.LocalizationManager.Instance["Search_MatchesPlural"]).Replace("• ", string.Empty), TotalMatches);

    public string Snippet { get; init; } = string.Empty;
    public string? QueryText { get; init; }

    // Built on first bind, so only the rows that are actually shown pay for it.
    private SnippetRun[]? _snippetRuns;
    public SnippetRun[] SnippetRuns => _snippetRuns ??= SearchViewModel.BuildSnippetRuns(Snippet, QueryText);
    public string SnippetKey { get; init; } = string.Empty;
    public bool IsArchived { get; init; }
    public bool IsSpam { get; init; }
    public bool IsArchivedOrSpam => IsArchived || IsSpam;

    public string DeepSearchTag => IsSpam
        ? (_spamTag ??= Localization.LocalizationManager.Instance["Search_Tag_Spam"])
        : (_archivedTag ??= Localization.LocalizationManager.Instance["Search_Tag_Archived"]);

    public IBrush NameColor => NameBrush;
    public IBrush SimBadgeRingColor => RingBrush;

    private (IBrush Bg, IBrush Fg)? _avatarColors;
    private (IBrush Bg, IBrush Fg) AvatarColors => _avatarColors ??= AvatarPalette.For(Address, DisplayName);

    public IBrush TimeColor => IsUnread ? TimeUnreadBrush : TimeBrush;

    public IBrush AvatarBgColor => AvatarColors.Bg;
    public IBrush AvatarTextColor => AvatarColors.Fg;
    public IBrush MatchBgColor => MatchBgBrush;
    public IBrush MatchTextColor => MatchTextBrush;

    public bool HasSameContent(SearchResultItem other) =>
        ThreadId == other.ThreadId &&
        MessageId == other.MessageId &&
        DisplayName == other.DisplayName &&
        Time == other.Time &&
        TotalMatches == other.TotalMatches &&
        IsUnread == other.IsUnread &&
        IsStarred == other.IsStarred &&
        IsKnown == other.IsKnown &&
        SimSlot == other.SimSlot &&
        ShowSimBadge == other.ShowSimBadge &&
        IsArchived == other.IsArchived &&
        IsSpam == other.IsSpam &&
        SnippetKey == other.SnippetKey;
}

public sealed record SearchSectionHeader(string Title, int Count, bool IsMessages);

/// <summary>The row under the first chats that shows the rest of them, or hides them again.</summary>
public sealed record SearchMoreRow(string Title, bool IsExpanded);

/// <summary>A chat found by its name or number: tapping it opens the chat, not a search inside it.</summary>
public sealed class SearchNameRow(SearchResultItem chat)
{
    public SearchResultItem Chat => chat;

    // An unsaved number or a sender name is its own title.
    public string NumberText { get; } = chat.IsKnown ? PhoneNumberNormalizer.FormatDisplay(chat.Address) : string.Empty;
    public bool HasNumber => NumberText.Length > 0;

    private SnippetRun[]? _nameRuns;
    public SnippetRun[] NameRuns => _nameRuns ??= SearchViewModel.BuildNameRuns(chat.DisplayName, chat.QueryText);
}

/// <summary>One link or place found in a message (Links / Places search results).</summary>
public sealed class LinkResultItem
{
    private static readonly IBrush TitleBrush = Palette.Accent(AccentRole.Text);
    private static readonly IBrush MutedBrush = Palette.Pick("#74787D", "#8A8F98");
    private static readonly IBrush IconBgBrush = Palette.Accent(AccentRole.Soft);

    public long ThreadId { get; init; }
    public long MessageId { get; init; }
    public string Address { get; init; } = string.Empty;
    public string ChatName { get; init; } = string.Empty;
    public string Initials { get; init; } = string.Empty;
    public int SubId { get; init; }
    public string Title { get; init; } = string.Empty;
    public string HostText { get; init; } = string.Empty;
    public string OpenUrl { get; init; } = string.Empty;
    public string Time { get; init; } = string.Empty;
    public bool IsPlace { get; init; }
    public bool IsArchived { get; init; }

    public string ChatLine => $"{ChatName} - {Time}";
    public string IconSource => IsPlace ? "location_on.png" : "link.png";

    public IBrush TitleColor => TitleBrush;
    public IBrush MutedColor => MutedBrush;
    public IBrush IconBgColor => IconBgBrush;

    public bool HasSameContent(LinkResultItem other) =>
        ThreadId == other.ThreadId &&
        MessageId == other.MessageId &&
        Title == other.Title &&
        ChatLine == other.ChatLine &&
        HostText == other.HostText;
}

public sealed class SearchViewModel : INotifyPropertyChanged
{
    private const string RecentSearchesKey = "search_recent_queries_v1";
    private readonly ISmsService? _smsService;
    private readonly IDateFormattingService _dateFormatter;

    private CancellationTokenSource? _searchCts;
    private readonly List<SearchResultItem> _allSearchResults = [];
    private IReadOnlyDictionary<int, int> _simSlotMap = new Dictionary<int, int>();
    private IReadOnlyList<SimCardInfo> _activeSims = [];
    private bool _isDualSim;

    private string _searchText = string.Empty;
    public string SearchText
    {
        get => _searchText;
        set
        {
            var wasInResults = IsInSearchResultsMode;
            if (SetField(ref _searchText, value))
            {
                _showAllChats = false;
                OnPropertyChanged(nameof(HasSearchText));
                OnPropertyChanged(nameof(IsSearchTextEmpty));
                // Only the first/last character flips the page; every other keystroke leaves the
                // visibility bindings alone.
                if (wasInResults != IsInSearchResultsMode)
                {
                    OnPropertyChanged(nameof(IsInSearchResultsMode));
                    OnPropertyChanged(nameof(IsInitialSearchMode));
                    NotifyResultModesChanged();
                }
                TriggerDebouncedSearch();
            }
        }
    }

    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);
    public bool IsSearchTextEmpty => string.IsNullOrWhiteSpace(SearchText);

    private FilterPillItem? _activeFilter;
    public FilterPillItem? ActiveFilter
    {
        get => _activeFilter;
        set
        {
            if (SetField(ref _activeFilter, value))
            {
                _showAllChats = false;
                // Rows (and the count) of the previous filter must not linger under the new one.
                SearchResultItems.Reset(Enumerable.Empty<object>());
                SearchLinkItems.Reset(Enumerable.Empty<LinkResultItem>());
                _allSearchResults.Clear();
                CategoryTabs.Clear();
                FoundCountText = string.Empty;
                OnPropertyChanged(nameof(HasResults));
                OnPropertyChanged(nameof(HasLinkResults));

                OnPropertyChanged(nameof(HasActiveFilter));
                OnPropertyChanged(nameof(HasNoActiveFilter));
                OnPropertyChanged(nameof(IsInSearchResultsMode));
                OnPropertyChanged(nameof(IsInitialSearchMode));
                NotifyResultModesChanged();
                TriggerDebouncedSearch();
            }
        }
    }

    public bool HasActiveFilter => ActiveFilter != null;
    public bool HasNoActiveFilter => ActiveFilter == null;

    public bool IsInSearchResultsMode => HasActiveFilter || HasSearchText;
    public bool IsInitialSearchMode => !IsInSearchResultsMode;

    // Links and Places list individual links, not chats, so they get their own results layout.
    public bool IsLinkMode => ActiveFilter?.FilterKind is SearchFilterKind.Links or SearchFilterKind.Places;
    public bool IsChatResultsMode => IsInSearchResultsMode && !IsLinkMode;
    public bool IsLinkResultsMode => IsInSearchResultsMode && IsLinkMode;

    private void NotifyResultModesChanged()
    {
        OnPropertyChanged(nameof(IsLinkMode));
        OnPropertyChanged(nameof(IsChatResultsMode));
        OnPropertyChanged(nameof(IsLinkResultsMode));
        OnPropertyChanged(nameof(HasNoResults));
        OnPropertyChanged(nameof(HasNoLinkResults));
        OnPropertyChanged(nameof(ShowSkeleton));
    }

    private bool _isSearching;
    public bool IsSearching
    {
        get => _isSearching;
        private set
        {
            if (SetField(ref _isSearching, value))
            {
                OnPropertyChanged(nameof(HasNoResults));
                OnPropertyChanged(nameof(HasNoLinkResults));
                OnPropertyChanged(nameof(ShowSkeleton));
            }
        }
    }

    private bool _isDeepSearchActive;
    public bool IsDeepSearchActive
    {
        get => _isDeepSearchActive;
        set
        {
            if (SetField(ref _isDeepSearchActive, value))
            {
                TriggerDebouncedSearch();
            }
        }
    }

    private string _foundCountText = string.Empty;
    public string FoundCountText
    {
        get => _foundCountText;
        private set => SetField(ref _foundCountText, value);
    }

    private string _noResultsText = string.Empty;
    public string NoResultsText
    {
        get => _noResultsText;
        private set => SetField(ref _noResultsText, value);
    }

    public ObservableCollection<RecentSearchItem> RecentSearches { get; } = [];
    public ObservableCollection<FilterPillItem> FilterPills { get; } = [];
    public ObservableCollection<CategoryTabItem> CategoryTabs { get; } = [];

    /// <summary>
    /// The rows of the results list: <see cref="SearchResultItem"/>s, and with a searched text also the
    /// <see cref="SearchNameRow"/>s above them and the headers of both sections.
    /// </summary>
    public FastObservableCollection<object> SearchResultItems { get; } = [];

    private bool _showAllChats;

    public ObservableCollection<FrequentContactItem> FrequentContacts { get; } = [];
    public bool HasFrequentContacts => FrequentContacts.Count > 0;
    public bool HasRecentSearches => RecentSearches.Count > 0;
    public bool HasNoRecentSearches => RecentSearches.Count == 0;
    public bool HasResults => SearchResultItems.Count > 0;
    public bool HasNoResults => IsChatResultsMode && !IsSearching && SearchResultItems.Count == 0;

    public FastObservableCollection<LinkResultItem> SearchLinkItems { get; } = [];
    public bool HasLinkResults => SearchLinkItems.Count > 0;
    public bool HasNoLinkResults => IsLinkResultsMode && !IsSearching && SearchLinkItems.Count == 0;

    // Placeholder rows are shown only while there is nothing on screen to keep: later keystrokes
    // keep the previous results visible until the new ones arrive.
    public bool ShowSkeleton => IsInSearchResultsMode && IsSearching &&
        (IsLinkMode ? SearchLinkItems.Count == 0 : SearchResultItems.Count == 0);

    public IReadOnlyList<int> SkeletonRows { get; } = Enumerable.Range(0, 9).ToArray();

    private string _noLinksText = string.Empty;
    public string NoLinksText
    {
        get => _noLinksText;
        private set => SetField(ref _noLinksText, value);
    }

    public SearchViewModel(ISmsService? smsService = null, IDateFormattingService? dateFormatter = null)
    {
        _smsService = smsService ?? IPlatformApplication.Current?.Services.GetService<ISmsService>();
        _dateFormatter = dateFormatter ?? IPlatformApplication.Current?.Services.GetService<IDateFormattingService>() ?? new DateFormattingService();

        LoadRecentSearches();
        PopulateDefaultFilterPills();
        RecentSearchesCleared += LoadRecentSearches;
    }

    private Task? _initializeTask;

    public Task InitializeAsync() => _initializeTask ??= Task.WhenAll(LoadSimFiltersAsync(), LoadFrequentContactsAsync());

    private async Task LoadFrequentContactsAsync()
    {
        if (_smsService is null)
            return;

        try
        {
            var contacts = await _smsService.GetFrequentContactsAsync(FrequentContactRemovals.GetAll());
            MainThread.BeginInvokeOnMainThread(() =>
            {
                FrequentContacts.Clear();
                foreach (var contact in contacts)
                    FrequentContacts.Add(new FrequentContactItem { Contact = contact });
                OnPropertyChanged(nameof(HasFrequentContacts));
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Loading frequent contacts failed: {ex}");
        }
    }

    public void RemoveFrequent(FrequentContactItem item)
    {
        FrequentContactRemovals.Remove(item.Contact.Address);
        FrequentContacts.Remove(item);
        OnPropertyChanged(nameof(HasFrequentContacts));
    }

    /// <summary>Raised when the saved queries were wiped from outside the search page.</summary>
    public static event Action? RecentSearchesCleared;

    public static void ClearSavedRecentSearches()
    {
        Preferences.Default.Remove(RecentSearchesKey);
        RecentSearchesCleared?.Invoke();
    }

    public void AddRecentSearch(string query)
    {
        var trimmed = query?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return;

        var existing = RecentSearches.FirstOrDefault(r => string.Equals(r.Query, trimmed, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            RecentSearches.Remove(existing);
        }

        RecentSearches.Insert(0, new RecentSearchItem(trimmed));

        while (RecentSearches.Count > 15)
        {
            RecentSearches.RemoveAt(RecentSearches.Count - 1);
        }

        SaveRecentSearches();
        NotifyRecentSearchesChanged();
    }

    public void RemoveRecentSearch(RecentSearchItem item)
    {
        if (item == null)
            return;

        if (RecentSearches.Remove(item))
        {
            SaveRecentSearches();
            NotifyRecentSearchesChanged();
        }
    }

    public void ClearRecentSearches()
    {
        RecentSearches.Clear();
        SaveRecentSearches();
        NotifyRecentSearchesChanged();
    }

    public void ClearSearchText()
    {
        SearchText = string.Empty;
    }

    public void ClearActiveFilter()
    {
        ActiveFilter = null;
        var chatsTab = CategoryTabs.FirstOrDefault(t => t.Kind == CategoryFilterKind.All);
        if (chatsTab != null)
        {
            SelectCategoryTab(chatsTab);
        }
    }

    public void ApplyFilter(FilterPillItem pill)
    {
        if (pill == null)
            return;

        ActiveFilter = pill;
    }

    public void ToggleDeepSearch()
    {
        IsDeepSearchActive = !IsDeepSearchActive;
    }

    public void SelectCategoryTab(CategoryTabItem selectedTab)
    {
        if (selectedTab == null)
            return;

        foreach (var tab in CategoryTabs)
        {
            tab.IsSelected = (tab == selectedTab);
        }

        ApplyCategoryFilter(selectedTab);
    }

    // Typing one more character mostly keeps the same rows; a Reset would rebind the whole list
    // (the visible lag after each search), so only changed rows are touched.
    // Each insert/remove/replace is its own list notification; past this many a reset is cheaper.
    private const int MaxIncrementalChanges = 40;

    private void ReplaceResults(IReadOnlyList<SearchResultItem> results)
    {
        var items = BuildRows(results);
        if (SearchResultItems.Count == 0 || items.Count == 0 ||
            ListSynchronizer.ExceedsChangeLimit(SearchResultItems, items, KeyOf, HasSameContent, MaxIncrementalChanges))
        {
            SearchResultItems.Reset(items);
            return;
        }

        ListSynchronizer.Sync(
            SearchResultItems,
            items,
            KeyOf,
            HasSameContent);
    }

    private List<object> BuildRows(IReadOnlyList<SearchResultItem> results)
    {
        // A filter alone finds chats, not names or messages: one plain list.
        if (results.Count == 0 || string.IsNullOrWhiteSpace(results[0].QueryText))
            return [.. results];

        var loc = Localization.LocalizationManager.Instance;
        var (shown, total, messages) = SearchSections.Split(results, r => r.MatchesName, r => r.MessageId > 0, _showAllChats);
        var rows = new List<object>(shown.Count + messages.Count + 3);

        if (total > 0)
        {
            rows.Add(new SearchSectionHeader(loc["Search_Chats"], total, IsMessages: false));
            foreach (var chat in shown)
                rows.Add(new SearchNameRow(chat));
            if (total > SearchSections.CollapsedChats)
                rows.Add(new SearchMoreRow(
                    _showAllChats ? loc["Search_ShowLess"] : string.Format(loc["Search_ShowMore"], total - shown.Count), _showAllChats));
        }

        if (messages.Count > 0)
        {
            rows.Add(new SearchSectionHeader(loc["Search_MessagesSection"], messages.Count, IsMessages: true));
            rows.AddRange(messages);
        }

        return rows;
    }

    private static (int Kind, long ThreadId, long MessageId) KeyOf(object row) => row switch
    {
        SearchResultItem result => (0, result.ThreadId, result.MessageId),
        SearchNameRow name => (1, name.Chat.ThreadId, 0),
        SearchSectionHeader header => (2, header.IsMessages ? 1 : 0, 0),
        _ => (3, 0, 0)
    };

    private static bool HasSameContent(object a, object b) => (a, b) switch
    {
        (SearchResultItem x, SearchResultItem y) => x.HasSameContent(y),
        (SearchNameRow x, SearchNameRow y) => x.Chat.HasSameContent(y.Chat),
        _ => a.Equals(b)
    };

    public void ToggleAllChats()
    {
        _showAllChats = !_showAllChats;
        if (CategoryTabs.FirstOrDefault(t => t.IsSelected) is { } tab)
            ApplyCategoryFilter(tab);
    }

    private void ApplyCategoryFilter(CategoryTabItem tab)
    {
        IEnumerable<SearchResultItem> filtered = tab.Kind switch
        {
            CategoryFilterKind.All => _allSearchResults,
            CategoryFilterKind.Unread => _allSearchResults.Where(r => r.IsUnread),
            CategoryFilterKind.Starred => _allSearchResults.Where(r => r.IsStarred),
            CategoryFilterKind.Known => _allSearchResults.Where(r => r.IsKnown),
            CategoryFilterKind.Unknown => _allSearchResults.Where(r => !r.IsKnown),
            CategoryFilterKind.Sim when tab.SimSlot.HasValue => _allSearchResults.Where(r => r.SimSlot == tab.SimSlot.Value),
            _ => _allSearchResults
        };

        var results = filtered.ToList();
        ReplaceResults(results);

        var loc = Localization.LocalizationManager.Instance;
        FoundCountText = string.Format(loc["Search_Found"] ?? "{0} found", results.Count);

        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(HasNoResults));
    }

    private void TriggerDebouncedSearch()
    {
        // Cancel() on an already-disposed source throws ObjectDisposedException, so the field
        // must never keep pointing at a disposed instance (clearing a filter, then picking
        // another one, used to crash here).
        var previous = _searchCts;
        _searchCts = null;
        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
            previous.Dispose();
        }

        if (!IsInSearchResultsMode)
        {
            SearchResultItems.Reset(Enumerable.Empty<object>());
            SearchLinkItems.Reset(Enumerable.Empty<LinkResultItem>());
            _allSearchResults.Clear();
            FoundCountText = string.Empty;
            CategoryTabs.Clear();
            IsSearching = false;
            OnPropertyChanged(nameof(HasResults));
            OnPropertyChanged(nameof(HasLinkResults));
            NotifyResultModesChanged();
            return;
        }

        // Flag the search as pending immediately so the "no results" state does not flash
        // during the debounce window.
        IsSearching = true;

        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(200, token);
                await ExecuteSearchAsync(token);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
                MainThread.BeginInvokeOnMainThread(() => IsSearching = false);
            }
        });
    }

    public async Task ExecuteSearchAsync(CancellationToken cancellationToken = default)
    {
        if (_smsService == null)
            return;

        try
        {
            // SIM slots are needed to label results; do not race the first search against the SIM load.
            await InitializeAsync();
            cancellationToken.ThrowIfCancellationRequested();

            var text = SearchText?.Trim();
            var filterKind = ActiveFilter?.FilterKind ?? SearchFilterKind.None;
            var simSlot = ActiveFilter?.SimSlot;

            var query = new SearchQuery(
                Text: text,
                FilterKind: filterKind,
                SimSlot: simSlot,
                IncludeArchivedAndSpam: IsDeepSearchActive
            );

            if (filterKind is SearchFilterKind.Links or SearchFilterKind.Places)
            {
                await ExecuteLinkSearchAsync(_smsService, query, cancellationToken);
                return;
            }

            var rawResults = await _smsService.SearchChatsAsync(query, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var now = DateTime.Now;
            var culture = CultureInfo.CurrentUICulture;
            var loc = Localization.LocalizationManager.Instance;

            var items = new List<SearchResultItem>(rawResults.Count);
            foreach (var r in rawResults)
            {
                var displayName = !string.IsNullOrWhiteSpace(r.ContactName)
                    ? r.ContactName
                    : PhoneNumberNormalizer.IsAlphanumeric(r.Address)
                        ? r.Address
                        : PhoneNumberNormalizer.FormatDisplay(r.Address);

                var initials = ThreadItem.GenerateInitials(displayName);
                // No sub id, or one in no slot (a removed SIM, or a vendor's own id), has no SIM to name, as in the chat.
                var slot = _simSlotMap.TryGetValue(r.SubId, out var mappedSlot) ? mappedSlot : _simSlotMap.Count > 0 || r.SubId <= 0 ? 0 : 1;


                items.Add(new SearchResultItem
                {
                    ThreadId = r.ThreadId,
                    MessageId = r.MessageId,
                    Address = r.Address,
                    DisplayName = displayName,
                    Initials = initials,
                    SubId = r.SubId,
                    SimSlot = slot,
                    ShowSimBadge = _isDualSim && slot > 0,
                    Time = _dateFormatter.FormatThreadTime(r.Timestamp, now, culture),
                    IsUnread = !r.IsRead,
                    IsStarred = r.IsStarred,
                    IsKnown = r.IsKnown,
                    MatchesName = r.MatchesName,
                    TotalMatches = r.TotalMatches,
                    Snippet = r.Snippet,
                    QueryText = text,
                    SnippetKey = r.Snippet + "|" + text,
                    IsArchived = r.IsArchived,
                    IsSpam = r.IsSpam
                });
            }

            MainThread.BeginInvokeOnMainThread(() =>
            {
                // An unhandled exception on the UI thread kills the app; a stale or failed
                // result must never do that.
                if (cancellationToken.IsCancellationRequested)
                    return;

                try
                {
                    if (SearchLinkItems.Count > 0)
                        SearchLinkItems.Reset(Enumerable.Empty<LinkResultItem>());

                    _allSearchResults.Clear();
                    _allSearchResults.AddRange(items);

                    // Update category tabs
                    UpdateCategoryTabs(items.Count);

                    var targetKind = ActiveFilter?.FilterKind switch
                    {
                        SearchFilterKind.Unread => CategoryFilterKind.Unread,
                        SearchFilterKind.Starred => CategoryFilterKind.Starred,
                        SearchFilterKind.Known => CategoryFilterKind.Known,
                        SearchFilterKind.Unknown => CategoryFilterKind.Unknown,
                        SearchFilterKind.Sim => CategoryFilterKind.Sim,
                        _ => (CategoryTabs.FirstOrDefault(t => t.IsSelected)?.Kind ?? CategoryFilterKind.All)
                    };
                    var targetSlot = ActiveFilter?.SimSlot;

                    var activeTab = CategoryTabs.FirstOrDefault(t =>
                        t.Kind == targetKind && (!targetSlot.HasValue || t.SimSlot == targetSlot.Value))
                        ?? CategoryTabs.FirstOrDefault();
                    if (activeTab != null)
                    {
                        foreach (var t in CategoryTabs)
                            t.IsSelected = (t == activeTab);
                        ApplyCategoryFilter(activeTab);
                    }
                    else
                    {
                        ReplaceResults(items);
                        FoundCountText = string.Format(loc["Search_Found"] ?? "{0} found", items.Count);
                    }

                    NoResultsText = loc["Search_NoResults"] ?? "No messages found";
                }
                catch (Exception)
                {
                    SearchResultItems.Reset(Enumerable.Empty<object>());
                }
                finally
                {
                    IsSearching = false;
                    OnPropertyChanged(nameof(HasResults));
                    OnPropertyChanged(nameof(HasNoResults));
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            MainThread.BeginInvokeOnMainThread(() => IsSearching = false);
        }
    }

    private async Task ExecuteLinkSearchAsync(ISmsService smsService, SearchQuery query, CancellationToken cancellationToken)
    {
        var raw = await smsService.SearchLinksAsync(query, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        var now = DateTime.Now;
        var culture = CultureInfo.CurrentUICulture;
        var loc = Localization.LocalizationManager.Instance;
        var isPlaces = query.FilterKind == SearchFilterKind.Places;
        var coordinatesLabel = loc["Search_Coordinates"];

        var items = new List<LinkResultItem>(raw.Count);
        foreach (var r in raw)
        {
            var chatName = !string.IsNullOrWhiteSpace(r.ContactName)
                ? r.ContactName
                : PhoneNumberNormalizer.IsAlphanumeric(r.Address)
                    ? r.Address
                    : PhoneNumberNormalizer.FormatDisplay(r.Address);

            items.Add(new LinkResultItem
            {
                ThreadId = r.ThreadId,
                MessageId = r.MessageId,
                Address = r.Address,
                ChatName = chatName,
                Initials = ThreadItem.GenerateInitials(chatName),
                SubId = r.SubId,
                Title = r.Title,
                HostText = r.Host.Length > 0 ? r.Host : coordinatesLabel,
                OpenUrl = r.OpenUrl,
                Time = _dateFormatter.FormatThreadTime(r.Timestamp, now, culture),
                IsPlace = isPlaces,
                IsArchived = r.IsArchived
            });
        }

        MainThread.BeginInvokeOnMainThread(() =>
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            try
            {
                _allSearchResults.Clear();
                CategoryTabs.Clear();
                SearchResultItems.Reset(Enumerable.Empty<object>());

                if (SearchLinkItems.Count == 0 || items.Count == 0 ||
                    ListSynchronizer.ExceedsChangeLimit(SearchLinkItems, items, i => (i.ThreadId, i.MessageId, i.Title), (a, b) => a.HasSameContent(b), MaxIncrementalChanges))
                {
                    SearchLinkItems.Reset(items);
                }
                else
                {
                    ListSynchronizer.Sync(
                        SearchLinkItems,
                        items,
                        i => (i.ThreadId, i.MessageId, i.Title),
                        (a, b) => a.HasSameContent(b));
                }

                FoundCountText = string.Format(loc["Search_Found"], items.Count);
                NoLinksText = loc[isPlaces ? "Search_NoPlaces" : "Search_NoLinks"];
            }
            catch (Exception)
            {
                SearchLinkItems.Reset(Enumerable.Empty<LinkResultItem>());
            }
            finally
            {
                IsSearching = false;
                OnPropertyChanged(nameof(HasResults));
                OnPropertyChanged(nameof(HasLinkResults));
                NotifyResultModesChanged();
            }
        });
    }

    private void UpdateCategoryTabs(int totalChatsCount)
    {
        var loc = Localization.LocalizationManager.Instance;
        var selected = CategoryTabs.FirstOrDefault(t => t.IsSelected);
        var previousKind = selected?.Kind ?? CategoryFilterKind.All;
        var previousSlot = selected?.SimSlot;

        var desired = new List<CategoryTabItem>
        {
            new() { Title = loc["Search_Chats"], Kind = CategoryFilterKind.All, Count = totalChatsCount },
            new() { Title = loc["Search_Filter_Unread"], Kind = CategoryFilterKind.Unread, Count = _allSearchResults.Count(r => r.IsUnread) },
            new() { Title = loc["Search_Filter_Starred"], Kind = CategoryFilterKind.Starred, Count = _allSearchResults.Count(r => r.IsStarred) },
            new() { Title = loc["Search_Filter_Known"], Kind = CategoryFilterKind.Known, Count = _allSearchResults.Count(r => r.IsKnown) },
            new() { Title = loc["Search_Filter_Unknown"], Kind = CategoryFilterKind.Unknown, Count = _allSearchResults.Count(r => !r.IsKnown) }
        };

        // Dynamic SIM tabs based on detected active SIMs (never hardcoded)
        foreach (var sim in _activeSims)
        {
            var slotNumber = sim.SlotIndex;
            var displayName = !string.IsNullOrWhiteSpace(sim.DisplayName)
                ? (_isDualSim ? $"SIM {slotNumber}: {sim.DisplayName}" : sim.DisplayName)
                : $"SIM {slotNumber}";

            desired.Add(new CategoryTabItem
            {
                Title = displayName,
                Kind = CategoryFilterKind.Sim,
                SimSlot = slotNumber,
                Count = _allSearchResults.Count(r => r.SimSlot == slotNumber)
            });
        }

        foreach (var tab in desired)
            tab.ShowBadge = true;

        // Same tabs as last time (the usual case while typing): just refresh the counts instead
        // of tearing down and rebuilding the whole tab strip.
        var sameShape = CategoryTabs.Count == desired.Count;
        for (var i = 0; sameShape && i < desired.Count; i++)
            sameShape = CategoryTabs[i].Kind == desired[i].Kind && CategoryTabs[i].SimSlot == desired[i].SimSlot;

        if (sameShape)
        {
            for (var i = 0; i < desired.Count; i++)
            {
                CategoryTabs[i].Count = desired[i].Count;
                CategoryTabs[i].Title = desired[i].Title;
            }
            return;
        }

        CategoryTabs.Clear();
        foreach (var tab in desired)
        {
            tab.IsSelected = tab.Kind == previousKind && tab.SimSlot == previousSlot;
            CategoryTabs.Add(tab);
        }

        if (!CategoryTabs.Any(t => t.IsSelected))
            CategoryTabs[0].IsSelected = true;
    }

    /// <summary>The whole name, with the searched part coloured.</summary>
    public static SnippetRun[] BuildNameRuns(string name, string? queryText)
    {
        foreach (var variant in SearchTextHelper.BuildVariants(queryText))
        {
            var at = name.IndexOf(variant, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
                continue;

            var end = at + variant.Length;
            var runs = new List<SnippetRun>(3);
            if (at > 0)
                runs.Add(new SnippetRun(name[..at], false, SearchResultItem.NameBrush));
            runs.Add(new SnippetRun(name[at..end], true, SnippetMatchBrush));
            if (end < name.Length)
                runs.Add(new SnippetRun(name[end..], false, SearchResultItem.NameBrush));
            return [.. runs];
        }

        return [new SnippetRun(name, false, SearchResultItem.NameBrush)];
    }

    private static readonly IBrush SnippetNormalBrush = Palette.Pick("#595C61", "#9AA0AB");
    private static readonly IBrush SnippetMatchBrush = Palette.Pick("#946300", "#FAD998");

    public static SnippetRun[] BuildSnippetRuns(string snippet, string? queryText)
    {
        if (string.IsNullOrWhiteSpace(snippet))
            return [];

        var cleanSnippet = snippet.Replace('\r', ' ').Replace('\n', ' ').Trim();

        if (string.IsNullOrWhiteSpace(queryText))
        {
            var truncated = cleanSnippet.Length > 60 ? cleanSnippet.Substring(0, 60) + "..." : cleanSnippet;
            return [new SnippetRun(truncated, false, SnippetNormalBrush)];
        }

        var cleanQuery = queryText.Trim();
        var idx = cleanSnippet.IndexOf(cleanQuery, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            var truncated = cleanSnippet.Length > 60 ? cleanSnippet.Substring(0, 60) + "..." : cleanSnippet;
            return [new SnippetRun(truncated, false, SnippetNormalBrush)];
        }

        var start = Math.Max(0, idx - 18);
        if (start > 0 && char.IsLowSurrogate(cleanSnippet[start]))
            start--;

        var prefixLen = Math.Max(0, idx - start);
        var prefix = (start > 0 ? "..." : "") + (prefixLen > 0 ? cleanSnippet.Substring(start, prefixLen) : string.Empty);

        var matchLen = Math.Min(cleanQuery.Length, cleanSnippet.Length - idx);
        var match = cleanSnippet.Substring(idx, matchLen);

        var suffixStart = idx + matchLen;
        var maxSuffixLen = Math.Max(0, Math.Min(cleanSnippet.Length - suffixStart, 35));
        if (suffixStart + maxSuffixLen < cleanSnippet.Length && char.IsHighSurrogate(cleanSnippet[suffixStart + maxSuffixLen - 1]))
            maxSuffixLen--;

        var suffix = (maxSuffixLen > 0 ? cleanSnippet.Substring(suffixStart, maxSuffixLen) : string.Empty) +
                     (suffixStart + maxSuffixLen < cleanSnippet.Length ? "..." : "");

        var runs = new List<SnippetRun>(3);
        if (!string.IsNullOrEmpty(prefix))
            runs.Add(new SnippetRun(prefix, false, SnippetNormalBrush));

        runs.Add(new SnippetRun(match, true, SnippetMatchBrush));

        if (!string.IsNullOrEmpty(suffix))
            runs.Add(new SnippetRun(suffix, false, SnippetNormalBrush));

        return [.. runs];
    }

    private static readonly IBrush PrimaryColor = Palette.Accent(AccentRole.Text);
    private static readonly IBrush SecondaryColor = Palette.Pick("#665E53", "#9AA0AB");
    private static readonly IBrush TertiaryColor = Palette.Pick("#745C27", "#EBCB8B");

    private void PopulateDefaultFilterPills()
    {
        FilterPills.Clear();

        var primaryColor = PrimaryColor;
        var secondaryColor = SecondaryColor;

        var loc = Localization.LocalizationManager.Instance;

        FilterPills.Add(new FilterPillItem
        {
            Title = loc["Search_Filter_Unread"] ?? "Unread",
            QueryPrefix = "is:unread",
            FilterKind = SearchFilterKind.Unread,
            IconSource = "mail.png",
            IconTint = primaryColor
        });

        FilterPills.Add(new FilterPillItem
        {
            Title = loc["Search_Filter_Starred"] ?? "Starred",
            QueryPrefix = "is:starred",
            FilterKind = SearchFilterKind.Starred,
            IconSource = "star.png",
            IconTint = primaryColor
        });

        FilterPills.Add(new FilterPillItem
        {
            Title = loc["Search_Filter_Known"] ?? "Known",
            QueryPrefix = "is:known",
            FilterKind = SearchFilterKind.Known,
            IconSource = "person.png",
            IconTint = secondaryColor
        });

        FilterPills.Add(new FilterPillItem
        {
            Title = loc["Search_Filter_Unknown"] ?? "Unknown",
            QueryPrefix = "is:unknown",
            FilterKind = SearchFilterKind.Unknown,
            IconSource = "shield.png",
            IconTint = secondaryColor
        });

        FilterPills.Add(new FilterPillItem
        {
            Title = loc["Search_Filter_Links"] ?? "Links",
            QueryPrefix = "is:links",
            FilterKind = SearchFilterKind.Links,
            IconSource = "link.png",
            IconTint = secondaryColor
        });

        FilterPills.Add(new FilterPillItem
        {
            Title = loc["Search_Filter_Places"] ?? "Places",
            QueryPrefix = "is:places",
            FilterKind = SearchFilterKind.Places,
            IconSource = "location_on.png",
            IconTint = secondaryColor
        });
    }

    private async Task LoadSimFiltersAsync()
    {
        if (_smsService == null)
            return;

        try
        {
            var activeSims = await _smsService.GetActiveSimsAsync();
            _activeSims = activeSims ?? Array.Empty<SimCardInfo>();
            _isDualSim = await _smsService.IsDualSimAsync();
            _simSlotMap = await _smsService.GetSimSlotMapAsync();

            IBrush[] simColors =
            [
                PrimaryColor,
                TertiaryColor,
                SecondaryColor
            ];

            MainThread.BeginInvokeOnMainThread(() =>
            {
                var existingSims = FilterPills.Where(p => p.QueryPrefix.StartsWith("sim:")).ToList();
                foreach (var sim in existingSims)
                {
                    FilterPills.Remove(sim);
                }

                if (activeSims == null || activeSims.Count == 0)
                    return;

                var insertIndex = FilterPills.TakeWhile(p => p.QueryPrefix != "is:links").Count();

                for (var i = 0; i < activeSims.Count; i++)
                {
                    var sim = activeSims[i];
                    var slotNumber = sim.SlotIndex;
                    var displayName = !string.IsNullOrWhiteSpace(sim.DisplayName)
                        ? (_isDualSim ? $"SIM {slotNumber}: {sim.DisplayName}" : sim.DisplayName)
                        : $"SIM {slotNumber}";

                    var pill = new FilterPillItem
                    {
                        Title = displayName,
                        QueryPrefix = $"sim:{slotNumber}",
                        FilterKind = SearchFilterKind.Sim,
                        SimSlot = slotNumber,
                        IconSource = "sim_card.png",
                        IconTint = simColors[i % simColors.Length]
                    };

                    FilterPills.Insert(insertIndex + i, pill);
                }
            });
        }
        catch
        {
        }
    }

    private void LoadRecentSearches()
    {
        RecentSearches.Clear();

        var json = Preferences.Default.Get<string?>(RecentSearchesKey, null);
        if (json is not null)
        {
            try
            {
                var list = JsonSerializer.Deserialize(json, AppJsonContext.Default.ListString);
                if (list != null)
                {
                    foreach (var item in list)
                    {
                        if (!string.IsNullOrWhiteSpace(item))
                            RecentSearches.Add(new RecentSearchItem(item));
                    }
                }
            }
            catch
            {
            }
        }

        NotifyRecentSearchesChanged();
    }

    private void SaveRecentSearches()
    {
        try
        {
            var list = RecentSearches.Select(r => r.Query).ToList();
            var json = JsonSerializer.Serialize(list, AppJsonContext.Default.ListString);
            Preferences.Default.Set(RecentSearchesKey, json);
        }
        catch
        {
        }
    }

    private void NotifyRecentSearchesChanged()
    {
        OnPropertyChanged(nameof(HasRecentSearches));
        OnPropertyChanged(nameof(HasNoRecentSearches));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }
}
