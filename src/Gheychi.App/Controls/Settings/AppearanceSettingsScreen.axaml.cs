using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android;
using Gheychi.App.Services;
using Gheychi.App.Theming;
using Gheychi.App.Ui;
using Gheychi.Core.Services;

namespace Gheychi.App.Controls.Settings;

public partial class AppearanceSettingsScreen : SettingsScreen
{
    private readonly (Border Segment, AppTheme Theme)[] _themes;
    private readonly (Border Segment, string Language)[] _languages;
    private readonly (Border Segment, CalendarChoice Calendar)[] _calendars;
    private readonly Border[] _textSizes;
    private readonly List<(AccentScheme Scheme, Border Ring, Icon Check)> _accents = [];

    public AppearanceSettingsScreen()
    {
        InitializeComponent();
        _themes = [(ThemeSystem, AppTheme.Unspecified), (ThemeLight, AppTheme.Light), (ThemeDark, AppTheme.Dark)];
        _languages = [(LanguageSystem, string.Empty), (LanguageEnglish, AppPreferences.LanguageEnglish), (LanguagePersian, AppPreferences.LanguagePersian)];
        _calendars = [(CalendarLanguage, CalendarChoice.Language), (CalendarSolar, CalendarChoice.Solar), (CalendarGregorian, CalendarChoice.Gregorian)];
        _textSizes = [TextSizeSmall, TextSizeDefault, TextSizeLarge, TextSizeLargest];
        BuildAccentPicker();
#if !GOOGLE_PLAY
        // Same alias as the stock icon, with the Google Messages art (Gheychi.App.csproj).
        IconStockArt.Background = Brushes.Transparent;
        IconStockArt.Child = new Image
        {
            Source = new Avalonia.Media.Imaging.Bitmap(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Gheychi.App/UiAssets/AppIconGitHub/google.png")))
        };
        IconStockLabel.Text = "Google";
#endif
    }

    public override void OnShown()
    {
        SettingsUi.Select(new[] { StyleOriginal, StyleOneUi }, AppPreferences.UseOneUi ? StyleOneUi : StyleOriginal);
        var theme = AppPreferences.Theme;
        SettingsUi.Select(_themes.Select(t => t.Segment), _themes.FirstOrDefault(t => t.Theme == theme).Segment);
        ShowAccent(AccentScheme.Find(AppPreferences.Accent));
        ShowAppIcon(AppIconSwitcher.Current());
        SettingsUi.Select(_textSizes, _textSizes[Math.Clamp(AppPreferences.TextSize, 0, _textSizes.Length - 1)]);
        var language = AppPreferences.Language;
        SettingsUi.Select(_languages.Select(l => l.Segment), _languages.FirstOrDefault(l => l.Language == language).Segment);
        var calendar = AppPreferences.Calendar;
        SettingsUi.Select(_calendars.Select(c => c.Segment), _calendars.FirstOrDefault(c => c.Calendar == calendar).Segment);
        UpdateWallpaper();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ChatWallpapers.Changed += OnWallpaperChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ChatWallpapers.Changed -= OnWallpaperChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateWallpaper() => WallpaperValue.Text = WallpaperPicker.Describe(ChatWallpapers.Stored(0), global: true);

    private void OnWallpaperChanged(long threadId)
    {
        if (threadId == 0)
            UpdateWallpaper();
    }

    private async void OnWallpaperTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            await WallpaperPicker.ChooseAsync(0);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Choosing the wallpaper failed: {ex}");
        }
    }

    private void BuildAccentPicker()
    {
        var loc = LocalizationManager.Instance;
        var check = this.FindResource("Icon.Check") as Geometry;
        var ringColor = Palette.Pick("#1F1F1F", "#E6E6E6");
        var labelColor = Palette.Pick("#595C61", "#9AA0AB");

        foreach (var scheme in AccentScheme.All)
        {
            var tick = new Icon
            {
                Data = check,
                Foreground = Palette.Brush("#FFFFFF"),
                Width = 18,
                Height = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };
            var ring = new Border
            {
                Width = 46,
                Height = 46,
                CornerRadius = new CornerRadius(23),
                BorderThickness = new Thickness(2.5),
                BorderBrush = Palette.Transparent,
                Tag = ringColor,
                Child = new Border
                {
                    Margin = new Thickness(3),
                    CornerRadius = new CornerRadius(20),
                    Background = Palette.Brush(scheme.Swatch),
                    Child = tick
                }
            };
            var name = loc[scheme.NameKey];
            var item = new StackPanel
            {
                Spacing = 6,
                Margin = new Thickness(0, 0, 0, 8),
                Background = Palette.Transparent,
                Tag = scheme,
                Children =
                {
                    ring,
                    new TextBlock
                    {
                        Text = name,
                        FontSize = 11.5,
                        Foreground = labelColor,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
            AutomationProperties.SetName(item, name);
            item.Tapped += OnAccentTapped;
            AccentGrid.Children.Add(item);
            _accents.Add((scheme, ring, tick));
        }
    }

    private void ShowAccent(AccentScheme selected)
    {
        foreach (var (scheme, ring, check) in _accents)
        {
            var on = scheme == selected;
            ring.BorderBrush = on ? (IBrush)ring.Tag! : Palette.Transparent;
            check.IsVisible = on;
        }
    }

    private Border[] IconSegments => [IconGheychi, IconStock, IconBubble, IconDots, IconForum, IconLight];

    private void ShowAppIcon(string icon) =>
        SettingsUi.Select(IconSegments, IconSegments.FirstOrDefault(s => (string?)s.Tag == icon) ?? IconGheychi);

    // Unlike the other choices here, no restart: the launcher alias is switched while the app keeps running.
    private void OnIconTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            var icon = (sender as Border)?.Tag as string ?? AppPreferences.IconGheychi;
            if (icon == AppIconSwitcher.Current())
                return;

            AppIconSwitcher.Apply(icon);
            ShowAppIcon(icon);
            Toast.Show(LocalizationManager.Instance["Settings_IconChanged"]);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the app icon failed: {ex}");
        }
    }

    private async void OnAccentTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if ((sender as Control)?.Tag is not AccentScheme scheme || scheme == AccentScheme.Find(AppPreferences.Accent))
                return;

            var loc = LocalizationManager.Instance;
            if (!await Confirm(loc["Settings_RestartTitle"], loc["Settings_RestartAccentMessage"], loc["Settings_Restart"]))
                return;

            AppPreferences.Accent = scheme.Id;
            AppStatus.Restart();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the accent colour failed: {ex}");
        }
    }

    // Many colors are picked when a screen is built, so a theme is applied by restarting rather than live.
    private async void OnStyleTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            var oneUi = (sender as Control)?.Tag as string == "oneui";
            if (oneUi == AppPreferences.UseOneUi)
                return;
            var loc = LocalizationManager.Instance;
            if (!await Confirm(loc["Settings_RestartTitle"], loc["Settings_RestartThemeMessage"], loc["Settings_Restart"]))
                return;
            AppPreferences.UseOneUi = oneUi;
            AppStatus.Restart();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the interface style failed: {ex}");
        }
    }

    private async void OnThemeTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            var choice = _themes.FirstOrDefault(t => t.Segment == sender);
            if (choice.Segment is null || choice.Theme == AppPreferences.Theme)
                return;

            var loc = LocalizationManager.Instance;
            if (!await Confirm(loc["Settings_RestartTitle"], loc["Settings_RestartThemeMessage"], loc["Settings_Restart"]))
                return;

            AppPreferences.Theme = choice.Theme;
            ThemeState.ApplyToSystem(choice.Theme);
            AppStatus.Restart();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the theme failed: {ex}");
        }
    }

    private async void OnTextSizeTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            var step = Array.IndexOf(_textSizes, sender);
            if (step < 0 || step == AppPreferences.TextSize)
                return;

            var loc = LocalizationManager.Instance;
            if (!await Confirm(loc["Settings_RestartTitle"], loc["Settings_RestartTextSizeMessage"], loc["Settings_Restart"]))
                return;

            AppPreferences.TextSize = step;
            AppStatus.Restart();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the text size failed: {ex}");
        }
    }

    private async void OnLanguageTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            var choice = _languages.FirstOrDefault(l => l.Segment == sender);
            if (choice.Segment is null || choice.Language == AppPreferences.Language)
                return;

            var loc = LocalizationManager.Instance;
            if (!await Confirm(loc["Settings_RestartTitle"], loc["Settings_RestartMessage"], loc["Settings_Restart"]))
                return;

            AppPreferences.Language = choice.Language;
            AppStatus.Restart();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the language failed: {ex}");
        }
    }

    // Dates are formatted when lists are built and kept, so like the language the calendar is applied by restarting.
    private async void OnCalendarTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            var choice = _calendars.FirstOrDefault(c => c.Segment == sender);
            if (choice.Segment is null || choice.Calendar == AppPreferences.Calendar)
                return;

            var loc = LocalizationManager.Instance;
            if (!await Confirm(loc["Settings_RestartTitle"], loc["Settings_RestartCalendarMessage"], loc["Settings_Restart"]))
                return;

            AppPreferences.Calendar = choice.Calendar;
            AppStatus.Restart();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Changing the calendar failed: {ex}");
        }
    }
}
