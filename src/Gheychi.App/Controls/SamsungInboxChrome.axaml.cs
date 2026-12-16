using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Gheychi.App.Theming;
using Gheychi.App.ViewModels;

namespace Gheychi.App.Controls;

/// <summary>Overlay chrome; the virtualized conversation list remains owned by MessagesPage.</summary>
public partial class SamsungInboxChrome : UserControl
{
    public event EventHandler<TappedEventArgs>? SearchRequested;
    public event Action? MoreRequested;
    public event Action? FilterRequested;
    public event Action? AddFolderRequested;
    public event EventHandler<TappedEventArgs>? ComposeRequested;
    public event Action? TopRequested;
    public event Action? ContactsRequested;
    public event Action<FolderPill, bool>? FolderRequested;
    public event Action<ThreadItem>? ContactRequested;
    private bool _contacts;

    public SamsungInboxChrome()
    {
        InitializeComponent();
        ContactsList.Tapped += OnContactTapped;
    }

    public bool OwnsCategoryGesture(Visual? source) => source is not null && (ReferenceEquals(source, FolderCapsule) || FolderCapsule.IsVisualAncestorOf(source));

    public void SetScroll(double offset)
    {
        if (_contacts) return;
        Toolbar.Margin = new Thickness(9, Math.Max(10, 190 - offset), 9, 0);
        HeroTitle.RenderTransform = new TranslateTransform(0, -Math.Min(offset, 160) * .5);
        HeroTitle.Opacity = Math.Clamp(1 - offset / 90, 0, 1);
        var floating = offset >= 180;
        TopFade.IsVisible = floating;
        FolderCapsule.Background = ActionsCapsule.Background = floating ? MessageAppearance.ChromeFill : Brushes.Transparent;
        var shadow = floating && !ThemeState.IsDark ? BoxShadows.Parse("0 1 4 0 #16000000") : default;
        FolderCapsule.BoxShadow = ActionsCapsule.BoxShadow = shadow;
        ScrollTopButton.IsVisible = offset > 240;
    }

    public void ShowContacts(bool show)
    {
        _contacts = show;
        ContactsSurface.IsVisible = show;
        ContactsTab.Background = show ? MessageAppearance.BottomSelection : Brushes.Transparent;
        ConversationsTab.Background = show ? Brushes.Transparent : MessageAppearance.BottomSelection;
        HeroTitle.IsVisible = !show;
        Toolbar.IsVisible = !show;
        ScrollTopButton.IsVisible = false;
    }

    public void SetContacts(IReadOnlyList<ThreadItem> contacts, string emptyMessage)
    {
        ContactsList.ItemsSource = contacts;
        ContactsStatus.Text = contacts.Count == 0 ? emptyMessage : string.Empty;
    }

    private void OnContactTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as StyledElement)?.DataContext is ThreadItem contact)
            ContactRequested?.Invoke(contact);
    }
    private void OnFolderTapped(object? sender, TappedEventArgs e) { if ((sender as Control)?.DataContext is FolderPill pill) FolderRequested?.Invoke(pill, false); }
    private void OnFolderHolding(object? sender, HoldingRoutedEventArgs e) { if (e.HoldingState == HoldingState.Started && (sender as Control)?.DataContext is FolderPill pill) FolderRequested?.Invoke(pill, true); }
    private void OnSearchTapped(object? sender, TappedEventArgs e) => SearchRequested?.Invoke(this, e);
    private void OnMoreTapped(object? sender, TappedEventArgs e) => MoreRequested?.Invoke();
    private void OnFilterTapped(object? sender, TappedEventArgs e) => FilterRequested?.Invoke();
    private void OnAddFolderTapped(object? sender, TappedEventArgs e) => AddFolderRequested?.Invoke();
    private void OnComposeTapped(object? sender, TappedEventArgs e) => ComposeRequested?.Invoke(this, e);
    private void OnTopTapped(object? sender, TappedEventArgs e) => TopRequested?.Invoke();
    private void OnConversationsTapped(object? sender, TappedEventArgs e) { ShowContacts(false); TopRequested?.Invoke(); }
    private void OnContactsTapped(object? sender, TappedEventArgs e) { ShowContacts(true); ContactsRequested?.Invoke(); }
}
