using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Gheychi.App.Controls;
using Gheychi.App.Localization;
using Gheychi.App.Services;
using Gheychi.App.Theming;
using Gheychi.App.Ui;
using Gheychi.App.ViewModels;
using Gheychi.Core.Folders;

namespace Gheychi.App.Pages;

public partial class MessagesPage
{
    private SamsungInboxChrome? _samsungChrome;
    private bool _contactsLoading;

    private void InitializeSamsung(MessagesViewModel vm)
    {
        if (!MessageAppearance.OneUi) return;
        OriginalInboxHeader.Bind(IsVisibleProperty, new Binding(nameof(vm.IsSelectionMode)));
        OriginalComposeButton.IsVisible = false;
        ThreadsList.ItemTemplate = (IDataTemplate)this.FindResource("SamsungRow")!;
        _samsungChrome = new SamsungInboxChrome { DataContext = vm };
        _samsungChrome.Bind(IsVisibleProperty, new Binding(nameof(vm.IsNotSelectionMode)));
        _samsungChrome.SearchRequested += OnSearchBarTapped;
        _samsungChrome.ComposeRequested += OnComposeTapped;
        _samsungChrome.TopRequested += () => ScrollAnimator.ToTop(_threadsScroll);
        _samsungChrome.AddFolderRequested += AddSamsungFolder;
        _samsungChrome.FilterRequested += FilterSamsungInbox;
        _samsungChrome.MoreRequested += ShowSamsungMore;
        _samsungChrome.ContactsRequested += LoadSamsungContacts;
        _samsungChrome.ContactRequested += contact => OnComposeRecipientChosen(this, new ComposeRecipient(contact.Phone, contact.Name, null));
        _samsungChrome.FolderRequested += (pill, held) =>
        {
            if (!held) { vm.SelectFolder(pill.Id); return; }
            var folder = IPlatformApplication.Current?.Services.GetService<PreferencesFolderStore>()?.Find(pill.Id);
            _menuPill = pill;
            var menus = Menus;
            menus.FolderMenuTitle.Text = pill.Title;
            menus.FolderRenameItem.IsVisible = folder is { IsSmart: false };
            menus.FolderDeleteItem.IsVisible = folder is not null;
            MenuMotion.Open(menus.FolderMenuOverlay);
        };
        SamsungChromeHost.Children.Add(_samsungChrome);
    }

    private static Task<int> SamsungChoice(string[] choices) => Sheet.ShowAsync<int>(finish =>
    {
        var panel = new StackPanel { Margin = new Thickness(16, 8) };
        for (var i = 0; i < choices.Length; i++)
        {
            var choice = i;
            var button = new Button
            {
                Content = choices[i], Height = 48, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, FontFamily = MessageAppearance.Font,
                Foreground = MessageAppearance.ChromeText, Background = Avalonia.Media.Brushes.Transparent
            };
            button.Click += (_, _) => finish(choice);
            panel.Children.Add(button);
        }
        return panel;
    }, -1);

    private async void AddSamsungFolder()
    {
        try
        {
            if (await FolderDialogs.AskNameAsync(LocalizationManager.Instance["Folder_New"]) is not { } name) return;
            var store = IPlatformApplication.Current?.Services.GetService<PreferencesFolderStore>();
            var folder = store?.Add(name, FolderRules.DefaultIcon);
            if (folder is not null) Vm?.SelectFolder(folder.Id);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Creating category failed: {ex}"); }
    }

    private async void FilterSamsungInbox()
    {
        try
        {
            var loc = LocalizationManager.Instance;
            var selected = await SamsungChoice([loc["Folder_All"], loc["Search_Filter_Unread"]]);
            if (selected >= 0) Vm?.SetSamsungUnreadOnly(selected == 1);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Filtering inbox failed: {ex}"); }
    }

    private async void ShowSamsungMore()
    {
        try
        {
            var loc = LocalizationManager.Instance;
            var selected = await SamsungChoice([loc["Tab_Settings"], loc["Tab_Spam"], loc["Messages_Archive"]]);
            if (selected == 0) MainView.Current?.ShowSettings();
            else if (selected == 1) MainView.Current?.ShowSpam();
            else if (selected == 2) { OnSwipeStarted(); _swipeDragging = false; await SettleArchiveAsync(true, 0, 0); }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Opening inbox menu failed: {ex}"); }
    }

    private async void LoadSamsungContacts()
    {
        if (_contactsLoading || SmsService is not { } sms) return;
        _contactsLoading = true;
        try
        {
            var contacts = await sms.GetContactsAsync();
            var rows = contacts.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => new ThreadItem
                {
                    Name = c.Name, Phone = c.Number, Preview = c.Number, Time = string.Empty,
                    Initials = ThreadItem.GenerateInitials(c.Name), IsContact = true
                }).ToList();
            for (var i = 0; i < rows.Count; i++) rows[i].SetSection(i == 0, i == rows.Count - 1, false);
            _samsungChrome?.SetContacts(rows, LocalizationManager.Instance["Compose_NoContacts"]);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Loading contacts failed: {ex}"); }
        finally { _contactsLoading = false; }
    }
}
