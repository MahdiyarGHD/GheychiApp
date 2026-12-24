using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Gheychi.App.Localization;
using Gheychi.App.Platforms.Android;
using Gheychi.App.Platforms.Android.Mms;
using Gheychi.App.Theming;
using Gheychi.App.Ui;
using Gheychi.App.ViewModels;
using Gheychi.Core.Mms;
using Gheychi.Core.Scheduling;

namespace Gheychi.App.Controls;

// Attaching: "+" in the send button's place, the panel in the keyboard's, and above the box what is attached. The panel and the
// keyboard take turns the way the emoji panel and the keyboard do, see ChatView.Emoji.cs.
public partial class ChatView
{
    private const double TileSize = 68;
    private const long NoAttachAfterSendMs = 600;
    private const long NoSecondTileMs = 600;
    private static readonly TimeSpan BusyIsShownAfter = TimeSpan.FromMilliseconds(300);

    private AttachPanel? _attachPanel;
    private bool _attachOpen;
    private bool _attachWaitsForKeyboardDown;
    private bool _attachWaitsForKeyboardUp;

    // The panel takes the place of something as tall: the list keeps its offset.
    private bool _attachReplaces;

    private readonly List<AttachmentTile> _shownTiles = [];
    private bool _stripIsBusy;
    private bool _busyIsShown;
    private long _sentTick = -NoAttachAfterSendMs;
    private long _tileTick = -NoSecondTileMs;

    private void InitAttach()
    {
        MessageEntry.AddHandler(PointerPressedEvent, (_, _) =>
        {
            if (_attachOpen)
                CloseAttachPanel(showKeyboard: true);
        }, RoutingStrategies.Tunnel, handledEventsToo: true);

        // As for the send button: the box keeps the focus, and with it the keyboard.
        AttachArea.AddHandler(PointerReleasedEvent, (_, e) => e.Handled = true, RoutingStrategies.Tunnel);
        AttachTiles.Children.Add(BuildMoreTile());
        SizeChanged += (_, _) =>
        {
            if (!_attachOpen)
                return;

            // The list is laid out before the panel fits the new size, and may lose its end until then.
            var follows = _followTail;
            Dispatcher.UIThread.Post(() =>
            {
                FitAttachPanel();
                if (follows)
                    ScrollToEnd();
            });
        };
    }

    // ---- The panel --------------------------------------------------------------------------------

    private AttachPanel BuildAttachPanel()
    {
        // The list rides on the panel, over the header otherwise.
        ((Control)MessagesList.Parent!).ClipToBounds = true;
        var panel = new AttachPanel { Riders = [MessagesList, ComposerColumn], [Grid.RowProperty] = 3 };
        panel.TileTapped += OnAttachTile;
        panel.DraggedAway += () =>
        {
            _attachOpen = false;
            _swap++;
            TurnAttachIcon();
        };
        panel.RoomChanged += change =>
        {
            if (_attachReplaces || MessagesList.Scroll is not { } scroll)
                return;

            var target = new Vector(0, scroll.Offset.Y + change);
            var follows = _followTail;
            // Laid out taller first, a list near its end would arrive there and follow it from then on.
            if (change < 0 && !follows)
                scroll.Offset = target;
            UpdateLayout();
            scroll.Offset = target;
            UpdateLayout();
            _followTail = follows;
        };
        PageContent.Children.Add(panel);
        return panel;
    }

    private void FitAttachPanel()
    {
        if (_attachPanel is null || TopLevel.GetTopLevel(this) is not { } top || MessagesList.Parent is not Visual list)
            return;

        var keyboard = (_keyboardHeight > 0 ? _keyboardHeight : DefaultKeyboardHeight) - _navigationInset;
        var above = list.TranslatePoint(default, top)?.Y ?? 0;
        Replace(() => _attachPanel.Fit(keyboard, top.Bounds.Height - above - _navigationInset));
    }

    private void Replace(Action change)
    {
        _attachReplaces = true;
        change();
        _attachReplaces = false;
    }

    private void OnAttachTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        // The second tap of a double one on the send button, which was here a moment ago.
        if (Environment.TickCount64 - _sentTick < NoAttachAfterSendMs)
            return;

        if (_attachOpen)
            CloseAttachPanel();
        else
            OpenAttachPanel();
    }

    private void OnMenuAttachTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        MenuMotion.Close(HeaderMenuOverlay);
        OpenAttachPanel();
    }

    private void OpenAttachPanel()
    {
        if (_attachOpen)
        {
            if (!_attachWaitsForKeyboardDown)
                _attachPanel?.Expand();
            return;
        }

        if (!Composer.IsVisible)
            return;

        _attachPanel ??= BuildAttachPanel();
        // The keyboard may have grown a row since it came up.
        NoteKeyboard();

        // What stands under the box now makes way in the same layout.
        var replaces = EmojiPanelHost.IsVisible;
        var keyboardWasComing = _attachWaitsForKeyboardUp || _emojiWaitsForKeyboardUp;
        _attachWaitsForKeyboardUp = false;
        CloseEmojiPanel();
        if (_emojiWaitsForKeyboardUp)
        {
            _emojiWaitsForKeyboardUp = false;
            HideEmojiHost();
        }

        _attachOpen = true;
        _swap++;
        TurnAttachIcon();
        if (_inputPane is { State: InputPaneState.Open } || (MainView.Current?.CurrentKeyboardHeight ?? 0) > 0)
        {
            _attachWaitsForKeyboardDown = true;
            SetKeyboard(false);
            Fallback(() => _attachWaitsForKeyboardDown, () =>
            {
                _attachWaitsForKeyboardDown = false;
                ShowAttachPanel(slide: false);
            });
        }
        else
        {
            if (keyboardWasComing)
                SetKeyboard(false);
            ShowAttachPanel(slide: !replaces);
        }

        MainView.Current?.RefreshKeyboardInsets();
    }

    /// <summary>Takes the panel away; with <paramref name="showKeyboard"/> the keyboard comes up in its place.</summary>
    /// <param name="slide">False when something else takes its place, or nobody sees it.</param>
    private void CloseAttachPanel(bool showKeyboard = false, bool slide = true)
    {
        if (!_attachOpen)
            return;

        _attachOpen = false;
        _swap++;
        _attachWaitsForKeyboardDown = false;
        TurnAttachIcon();
        if (!showKeyboard)
        {
            HideAttachPanel(slide);
            return;
        }

        _attachWaitsForKeyboardUp = true;
        MessageEntry.Focus();
        SetKeyboard(true);
        MainView.Current?.RefreshKeyboardInsets();
        Fallback(() => _attachWaitsForKeyboardUp, () =>
        {
            _attachWaitsForKeyboardUp = false;
            HideAttachPanel(slide: true);
            MainView.Current?.RefreshKeyboardInsets();
        });
    }

    private void ShowAttachPanel(bool slide)
    {
        if (!_attachOpen)
            return;

        FitAttachPanel();
        if (slide)
            _attachPanel!.Open();
        else
            Replace(() => _attachPanel!.Open(slide: false));
    }

    private void HideAttachPanel(bool slide)
    {
        if (_attachOpen)
            return;

        if (slide)
            _attachPanel?.Close();
        else
            Replace(() => _attachPanel?.Close(slide: false));
    }

    // The keyboard is up or down now, see OnInputPaneChanged.
    private void SettleAttachSwap()
    {
        if (_attachWaitsForKeyboardDown && _inputPane is { State: InputPaneState.Closed })
        {
            _attachWaitsForKeyboardDown = false;
            ShowAttachPanel(slide: false);
        }
        else if (_attachWaitsForKeyboardUp && _inputPane is { State: InputPaneState.Open })
        {
            _attachWaitsForKeyboardUp = false;
            HideAttachPanel(slide: false);
        }
    }

    // The emoji panel takes this one's place.
    private void MakeWayForEmoji()
    {
        CloseAttachPanel(slide: false);
        if (!_attachWaitsForKeyboardUp)
            return;

        _attachWaitsForKeyboardUp = false;
        HideAttachPanel(slide: false);
        SetKeyboard(false);
    }

    // "+" turns into "x".
    private void TurnAttachIcon()
    {
        AutomationProperties.SetName(AttachButton, LocalizationManager.Instance[_attachOpen ? "Attach_Close" : "Attach_Open"]);
        if (ElementComposition.GetElementVisual(AttachButtonIcon) is not { } visual)
            return;

        var angle = _attachOpen ? (float)(Math.PI / 4) : 0;
        visual.CenterPoint = new Vector3D(AttachButtonIcon.Width / 2, AttachButtonIcon.Height / 2, 0);
        var turn = visual.Compositor.CreateScalarKeyFrameAnimation();
        turn.InsertKeyFrame(0, visual.RotationAngle);
        turn.InsertKeyFrame(1, angle, new CubicEaseOut());
        turn.Duration = TimeSpan.FromMilliseconds(200);
        // What stays when the animation ends.
        visual.RotationAngle = angle;
        visual.StartAnimation("RotationAngle", turn);
    }

    // ---- What a tile does ---------------------------------------------------------------------------

    private async void OnAttachTile(AttachTile tile)
    {
        // A double tap: the picker behind the first one would lose what is chosen in it.
        if (Vm is not { CanReply: true } vm || Environment.TickCount64 - _tileTick < NoSecondTileMs)
            return;

        _tileTick = Environment.TickCount64;
        var threadId = vm.Thread.ThreadId;
        switch (tile)
        {
            case AttachTile.Gallery:
                await vm.PickAsync(AttachmentSource.Gallery);
                break;
            case AttachTile.Camera:
                await vm.PickAsync(AttachmentSource.Camera);
                break;
            case AttachTile.File:
                await vm.PickAsync(AttachmentSource.File);
                break;
            case AttachTile.Contact:
                await vm.PickAsync(AttachmentSource.Contact);
                break;
            case AttachTile.Location:
                Toast.Show(LocalizationManager.Instance[LocationShare.Open(vm.Thread.ThreadId) ? "Attach_LocationHint" : "Attach_NoMap"]);
                break;
            case AttachTile.Schedule when await PickSendTimeAsync(vm) is { } at && IsStillOpen(threadId):
                vm.SetSendTime(at);
                await OfferExactAlarmsAsync(vm);
                break;
        }
    }

    // ---- Above the box ------------------------------------------------------------------------------

    // Also for every key that is pressed: nothing is built or laid out that did not change.
    private void UpdateAttachments()
    {
        if (Vm is not { } vm)
            return;

        var attachments = vm.Attachments;
        ShowBusySoon(attachments);
        UpdateStrip(attachments);

        var texts = LocalizationManager.Instance;
        var time = attachments.SendAtMillis is { } at ? string.Format(texts["Attach_SendsAt"], vm.Pending.Describe(at)) : null;
        var state = _busyIsShown ? texts["Attach_Preparing"] : attachments.Summary;
        AttachSummary.Text = state.Length > 0 && time is not null ? $"{state}. {time}" : state + time;
        AttachDropTime.IsVisible = time is not null;
        AttachSummaryRow.IsVisible = AttachSummary.Text.Length > 0;
        AttachArea.IsVisible = AttachStrip.IsVisible || AttachSummaryRow.IsVisible;

        SendLabel.Text = texts[vm.Thread.IsGroup || (attachments.HasItems && attachments.SendsMms) ? "Attach_MmsLabel" : "Chat_SendLabel"];
        if (_composerUpdateQueued)
            return;

        UpdateSendButton();
        UpdateCounter();
    }

    // A few small files are copied before anyone could read that they are.
    private void ShowBusySoon(ChatAttachments attachments)
    {
        if (!attachments.IsBusy)
        {
            _stripIsBusy = _busyIsShown = false;
            return;
        }

        if (_stripIsBusy)
            return;

        _stripIsBusy = true;
        DispatcherTimer.RunOnce(() =>
        {
            if (!_stripIsBusy || Vm?.Attachments.IsBusy != true)
                return;

            _busyIsShown = true;
            UpdateAttachments();
        }, BusyIsShownAfter);
    }

    private void UpdateStrip(ChatAttachments attachments)
    {
        var tiles = attachments.Tiles;
        if (_shownTiles.SequenceEqual(tiles, ReferenceEqualityComparer.Instance))
            return;

        var grew = tiles.Count > _shownTiles.Count;
        for (var i = _shownTiles.Count - 1; i >= 0; i--)
        {
            if (tiles.Contains(_shownTiles[i]))
                continue;

            _shownTiles.RemoveAt(i);
            AttachTiles.Children.RemoveAt(i);
        }

        // At the end, or where one was that could not be removed.
        for (var i = 0; i < tiles.Count; i++)
        {
            if (i < _shownTiles.Count && ReferenceEquals(_shownTiles[i], tiles[i]))
                continue;

            _shownTiles.Insert(i, tiles[i]);
            AttachTiles.Children.Insert(i, BuildTile(tiles[i]));
        }

        AttachStrip.IsVisible = tiles.Count > 0;
        if (grew)
            Dispatcher.UIThread.Post(() => AttachStrip.Reveal(AttachTiles.Children[^1]), DispatcherPriority.Background);
    }

    private Control BuildTile(AttachmentTile tile)
    {
        var name = tile.Name.Length > 0 ? tile.Name : LocalizationManager.Instance["Mms_File"];
        Control face = tile.Thumbnail is { } thumbnail
            ? new Image { Source = thumbnail, Stretch = Stretch.UniformToFill, Width = TileSize, Height = TileSize }
            : new StackPanel
            {
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new Icon
                    {
                        Data = Application.Current?.FindResource(tile.Kind switch
                        {
                            MmsAttachmentKind.Photo => "Icon.Photo",
                            MmsAttachmentKind.Video => "Icon.Play",
                            MmsAttachmentKind.Audio => "Icon.Audio",
                            MmsAttachmentKind.Contact => "Icon.Person",
                            _ => "Icon.File"
                        }) as Geometry,
                        Width = 22,
                        Height = 22,
                        Foreground = Palette.Accent(AccentRole.Text),
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = tile.Kind == MmsAttachmentKind.Contact ? System.IO.Path.GetFileNameWithoutExtension(name) : name,
                        FontSize = 11,
                        MaxWidth = 60,
                        MaxLines = 1,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Foreground = Sheet.Ink,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            };

        // The circle is as small as in the design; what the finger touches is not.
        var remove = new Border
        {
            Width = 34,
            Height = 34,
            Background = Palette.Transparent,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Border
            {
                Width = 22,
                Height = 22,
                Margin = new Thickness(0, 3, 3, 0),
                CornerRadius = new CornerRadius(11),
                Background = Sheet.Surface,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Child = CloseIcon(12)
            }
        };
        AutomationProperties.SetName(remove, string.Format(LocalizationManager.Instance["Attach_Remove"], name));
        remove.Tapped += (_, e) =>
        {
            e.Handled = true;
            _ = Vm?.RemoveAttachmentAsync(tile);
        };

        return new Border
        {
            Width = TileSize,
            Height = TileSize,
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Background = Sheet.Surface,
            Child = new Panel { Children = { face, remove } }
        };
    }

    private Control BuildMoreTile()
    {
        var more = new Panel
        {
            Width = TileSize,
            Height = TileSize,
            Background = Palette.Transparent,
            Children =
            {
                new Rectangle
                {
                    RadiusX = 14,
                    RadiusY = 14,
                    Stroke = Sheet.Muted,
                    StrokeThickness = 1,
                    StrokeDashArray = [4, 3]
                },
                new Icon
                {
                    Data = Application.Current?.FindResource("Icon.Plus") as Geometry,
                    Width = 22,
                    Height = 22,
                    Foreground = Sheet.Muted,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        AutomationProperties.SetName(more, LocalizationManager.Instance["Attach_More"]);
        more.Tapped += (_, e) =>
        {
            e.Handled = true;
            OpenAttachPanel();
        };
        return more;
    }

    private Icon CloseIcon(double size) => new()
    {
        Data = Application.Current?.FindResource("Icon.Close") as Geometry,
        Width = size,
        Height = size,
        Foreground = Sheet.Ink,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private void OnDropTimeTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        Vm?.SetSendTime(null);
    }

    // ---- Sending --------------------------------------------------------------------------------------

    private async Task SendAttachedAsync(ChatViewModel vm)
    {
        if (vm.Attachments.SendAtMillis is { } at)
        {
            // The box was left open until the time had come.
            if (!SendSchedule.IsAcceptable(at, DateTimeOffset.Now))
            {
                vm.SetSendTime(null);
                Toast.Show(LocalizationManager.Instance["Chat_ScheduleTooSoon"]);
                return;
            }

            if (vm.ScheduleDraft(at))
                OnScheduled(vm, at);
            return;
        }

        var threadId = vm.Thread.ThreadId;
        if (!await vm.SendAttachedAsync() || !IsStillOpen(threadId))
            return;

        NoteSent();
        ScrollToEnd();
    }

    private void OnScheduled(ChatViewModel vm, long at)
    {
        NoteSent();
        ReleaseInputFocus();
        Toast.Show(string.Format(
            LocalizationManager.Instance[vm.Pending.CanFireExactly ? "Chat_Scheduled" : "Chat_ScheduledInexact"], vm.Pending.Describe(at)));
    }

    private void NoteSent()
    {
        _sentTick = Environment.TickCount64;
        CloseAttachPanel();
    }
}
