using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Gheychi.App.Theming;
using Gheychi.Core.Services;

namespace Gheychi.App.ViewModels;

public sealed class ThreadItem : INotifyPropertyChanged
{
    private static readonly IBrush DangerBrush = Palette.Brush("#D64545");
    private static readonly IBrush TimeNormalBrush = Palette.Brush("#8A8F98");
    private static readonly IBrush PreviewBrush = Palette.Pick("#5E6166", "#9AA0AB");
    private static readonly IBrush NameReadBrush = Palette.Pick("#3B3D40", "#C9CED4");
    private static readonly IBrush NameUnreadBrush = Palette.Pick("#000000", "#FFFFFF");
    private static readonly IBrush PreviewUnreadBrush = Palette.Pick("#1B1E24", "#F1F3F5");
    private static readonly IBrush TimeUnreadBrush = Palette.Pick("#1B1E24", "#F1F3F5");
    private static readonly IBrush AvatarBgSelectedBrush = AvatarPalette.SelectionAccentFill;
    private static readonly IBrush IconTintBrush = Palette.Pick("#393B3E", "#DDDEDF");
    private static readonly IBrush SelectedRowBrush = Palette.Accent(AccentRole.Solid, ThemeState.IsDark ? (byte)0x26 : (byte)0x14);

    private static readonly Thickness FailedPreviewMargin = new(20, 0, 0, 0);

    public static IBrush IconTintColor => IconTintBrush;

    private bool _sectionFirst;
    private bool _sectionLast;
    private bool _sectionGap;
    public CornerRadius SectionRadius => !MessageAppearance.OneUi ? default :
        new(_sectionFirst ? 24 : 0, _sectionFirst ? 24 : 0, _sectionLast ? 24 : 0, _sectionLast ? 24 : 0);
    public Thickness SectionMargin => new(0, 0, 0, _sectionGap ? 16 : 0);
    public bool ShowSeparator => MessageAppearance.OneUi && !_sectionLast;
    public IBrush SectionFill => MessageAppearance.OneUi ? MessageAppearance.Surface : Palette.Transparent;

    public void SetSection(bool first, bool last, bool gap)
    {
        if ((_sectionFirst, _sectionLast, _sectionGap) == (first, last, gap))
            return;
        (_sectionFirst, _sectionLast, _sectionGap) = (first, last, gap);
        OnPropertyChanged(nameof(SectionRadius));
        OnPropertyChanged(nameof(SectionMargin));
        OnPropertyChanged(nameof(ShowSeparator));
    }

    public long ThreadId { get; init; }
    public int SubId { get; init; }
    public required string Name { get; init; }
    public required string Initials { get; init; }
    public string? IconFile { get; init; }
    public required string Time { get; init; }
    private readonly string _preview = string.Empty;
    public required string Preview
    {
        get => _preview;
        init => _preview = MessagePreview.SingleLine(value);
    }
    public string Phone { get; init; } = string.Empty;

    /// <summary>The number to look the contact's picture up by; none for a sender name, which is nobody's contact.</summary>
    public string? PhotoAddress =>
        Phone.Length == 0 || Gheychi.Core.Services.PhoneNumberNormalizer.IsAlphanumeric(Phone) ? null : Phone;
    public bool HasFailed { get; init; }
    public int TotalCount { get; init; }
    public bool HasDraft { get; init; }

    /// <summary>What the smart folders look at; set when the inbox is built.</summary>
    public bool IsContact { get; init; }
    public bool IsSender { get; init; }
    public bool HasCode { get; init; }

    /// <summary>The moment the conversation sorts by (its last message or draft); a row that is unpinned goes back by it.</summary>
    public DateTime Timestamp { get; init; }

    private bool _isPinned;
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned == value) return;
            _isPinned = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowBadgeRow));
            OnPropertyChanged(nameof(SamsungPreviewMargin));
        }
    }

    private bool _isMuted;
    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted == value) return;
            _isMuted = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowBadgeRow));
            OnPropertyChanged(nameof(SamsungPreviewMargin));
        }
    }

    private int _count;
    public int Count
    {
        get => _count;
        set
        {
            if (_count == value) return;
            _count = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CountText));
        }
    }

    /// <summary>Raised, from whichever thread, when any conversation turns read or unread: the folder tabs count them.</summary>
    public static event Action? UnreadChanged;

    private bool _isUnread;
    public bool IsUnread
    {
        get => _isUnread;
        set
        {
            if (_isUnread == value) return;
            _isUnread = value;
            UnreadChanged?.Invoke();
            OnPropertyChanged();
            OnPropertyChanged(nameof(NameColor));
            OnPropertyChanged(nameof(NameFont));
            OnPropertyChanged(nameof(PreviewColor));
            OnPropertyChanged(nameof(PreviewFont));
            OnPropertyChanged(nameof(TimeColor));
            OnPropertyChanged(nameof(ShowBadgeRow));
            OnPropertyChanged(nameof(SamsungPreviewMargin));
        }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsNotSelected));
            OnPropertyChanged(nameof(AvatarBgColor));
            OnPropertyChanged(nameof(ShowIcon));
            OnPropertyChanged(nameof(ShowInitials));
            OnPropertyChanged(nameof(SamsungShowPerson));
            OnPropertyChanged(nameof(SamsungShowInitials));
            OnPropertyChanged(nameof(RowBackgroundColor));
        }
    }

    public bool IsNotSelected => !IsSelected;

    // Row visuals as plain bindings: a trigger per row (each with its own theme binding) was the costly way to do this.
    public bool SamsungShowPerson => !IsContact && !IsSelected;
    public bool SamsungShowInitials => IsContact && !IsSelected;
    public Thickness SamsungPreviewMargin => new(0, 2, ShowBadgeRow ? 18 : 0, 0);
    public string SamsungInitials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(GenerateInitials));
    public bool ShowIcon => HasIcon && !_isSelected;
    public bool ShowInitials => HasNoIcon && !_isSelected;
    public IBrush RowBackgroundColor => _isSelected ? SelectedRowBrush : Palette.Transparent;
    /// <summary>The line under the time: the mute icon, the unread count, the pin, or any combination.</summary>
    public bool ShowBadgeRow => _isUnread || _isPinned || _isMuted;
    public string CountText => Count > 0 ? Count.ToString() : string.Empty;
    public Thickness PreviewMargin => HasFailed ? FailedPreviewMargin : default;
    public bool HasIcon => !string.IsNullOrEmpty(IconFile);
    public bool HasNoIcon => string.IsNullOrEmpty(IconFile);
    public bool IsNotFailed => !HasFailed;

    /// <summary>False for sender names and short codes, which cannot be dialled.</summary>
    public bool CanCall => Gheychi.Core.Services.ThreadProfileActions.CanCall(Gheychi.Core.Services.PhoneNumberNormalizer.ToSendAddress(Phone));

    // Unread threads are brighter and bolder than read ones.
    public IBrush NameColor => MessageAppearance.OneUi ? MessageAppearance.Name : _isUnread ? NameUnreadBrush : NameReadBrush;
    public FontFamily NameFont => _isUnread ? AppFonts.Bold : AppFonts.Regular;
    public FontFamily PreviewFont => !MessageAppearance.OneUi && _isUnread ? AppFonts.Bold : AppFonts.Regular;
    public IBrush TimeColor => HasFailed ? DangerBrush : MessageAppearance.OneUi ? MessageAppearance.Secondary : _isUnread ? TimeUnreadBrush : TimeNormalBrush;
    private (IBrush Bg, IBrush Fg)? _avatarColors;
    private (IBrush Bg, IBrush Fg) AvatarColors => _avatarColors ??= AvatarPalette.For(Phone, Name);

    public IBrush PreviewColor => HasFailed ? DangerBrush : MessageAppearance.OneUi ? MessageAppearance.Secondary : _isUnread ? PreviewUnreadBrush : PreviewBrush;
    public IBrush AvatarBgColor => IsSelected ? AvatarBgSelectedBrush : MessageAppearance.OneUi ? SamsungAvatarColors.Bg : AvatarColors.Bg;
    public IBrush AvatarTextColor => MessageAppearance.OneUi ? SamsungAvatarColors.Fg : AvatarColors.Fg;
    private (IBrush Bg, IBrush Fg)? _samsungAvatarColors;
    private (IBrush Bg, IBrush Fg) SamsungAvatarColors => _samsungAvatarColors ??= AvatarPalette.ForSamsung(Phone, Name, IsContact);
    public IBrush SelectionCheckColor => AvatarPalette.CutoutForeground;

    public bool HasSameContent(ThreadItem other) =>
        ThreadId == other.ThreadId &&
        SubId == other.SubId &&
        Name == other.Name &&
        Initials == other.Initials &&
        IconFile == other.IconFile &&
        Time == other.Time &&
        Preview == other.Preview &&
        Phone == other.Phone &&
        HasFailed == other.HasFailed &&
        HasDraft == other.HasDraft &&
        IsPinned == other.IsPinned &&
        IsMuted == other.IsMuted &&
        TotalCount == other.TotalCount &&
        Count == other.Count &&
        IsUnread == other.IsUnread;

    public void MarkAsRead()
    {
        IsUnread = false;
        Count = 0;
    }

    public void MarkAsUnread()
    {
        IsUnread = true;
        if (Count == 0)
            Count = 1;
    }

    public static ThreadItem Empty { get; } = new()
    {
        Name = string.Empty,
        Initials = string.Empty,
        Time = string.Empty,
        Preview = string.Empty
    };

    /// <summary>A row for a conversation known only by its id, name and address, e.g. one opened from a notification before the inbox is loaded.</summary>
    public static ThreadItem ForConversation(long threadId, int subId, string name, string address)
    {
        var phone = Gheychi.Core.Services.PhoneNumberNormalizer.FormatDisplay(address);
        var title = string.IsNullOrWhiteSpace(name) ? phone : name;
        return new ThreadItem
        {
            ThreadId = threadId,
            SubId = Math.Max(0, subId),
            Name = title,
            Phone = phone,
            Initials = GenerateInitials(title),
            IconFile = DetectIcon(title, address),
            Time = string.Empty,
            Preview = string.Empty
        };
    }

    public static string GenerateInitials(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "?";

        if (IsNumber(name))
            return string.Empty;

        var trimmed = name.TrimStart();
        foreach (var c in trimmed)
        {
            if (char.IsLetterOrDigit(c))
                return char.ToUpperInvariant(c).ToString();
        }

        return StringInfo.GetNextTextElement(trimmed);
    }

    /// <summary>A name with no letter in it, only digits and the signs of a number or a code (+98 912 000 0003, *123#).</summary>
    public static bool IsNumber(string name)
    {
        var hasDigit = false;
        foreach (var c in name)
        {
            if (char.IsLetter(c))
                return false;
            hasDigit |= char.IsDigit(c);
        }

        return hasDigit || name.TrimStart() is ['+' or '*' or '#', ..];
    }

    public static string? DetectIcon(string name, string address)
    {
        var combined = $"{name} {address}".ToLowerInvariant();
        if (combined.Contains("bank") || combined.Contains("بانک") || combined.Contains("mellat") ||
            combined.Contains("melli") || combined.Contains("saman") || combined.Contains("pasargad") ||
            combined.Contains("parsian") || combined.Contains("tejarat") || combined.Contains("keshavarzi") ||
            combined.Contains("maskan") || combined.Contains("saderat") || combined.Contains("refah"))
            return "bank.png";

        if (combined.Contains("snapp") || combined.Contains("tap30") || combined.Contains("tapsi") ||
            combined.Contains("post") || combined.Contains("پست") || combined.Contains("delivery") ||
            combined.Contains("courier") || combined.Contains("truck") || combined.Contains("فدک"))
            return "truck.png";

        if (combined.Contains("wallex") || combined.Contains("والکس") || combined.Contains("nobitex") ||
            combined.Contains("نوبیتکس") || combined.Contains("bitcoin") || combined.Contains("رمز") ||
            combined.Contains("صرافی"))
            return "bitcoin.png";

        return IsNumber(name) ? "person.png" : null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
