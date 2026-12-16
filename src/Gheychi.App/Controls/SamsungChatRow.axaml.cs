using System.ComponentModel;
using Avalonia.Controls;
using Gheychi.App.ViewModels;

namespace Gheychi.App.Controls;

public partial class SamsungChatRow : UserControl
{
    private ChatMessage? _message;

    public SamsungChatRow()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateBubbleWidth();
        DataContextChanged += (_, _) => TrackMessage();
        AttachedToVisualTree += (_, _) => TrackMessage();
        DetachedFromVisualTree += (_, _) =>
        {
            if (_message is not null) _message.PropertyChanged -= OnMessageChanged;
            _message = null;
        };
    }

    private void TrackMessage()
    {
        if (_message is not null) _message.PropertyChanged -= OnMessageChanged;
        _message = DataContext as ChatMessage;
        if (_message is not null) _message.PropertyChanged += OnMessageChanged;
        UpdateBubbleWidth();
    }

    private void OnMessageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatMessage.IsSelectionMode)) UpdateBubbleWidth();
    }

    private void UpdateBubbleWidth()
    {
        if (Bounds.Width <= 0) return;
        var selectionWidth = _message?.IsSelectionMode == true ? 30 : 0;
        MessageBubble.MaxWidth = Math.Clamp(Bounds.Width - 108 - selectionWidth, 100, 240);
    }
}
