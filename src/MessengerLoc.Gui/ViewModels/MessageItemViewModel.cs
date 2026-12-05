using CommunityToolkit.Mvvm.ComponentModel;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Gui.ViewModels;

public sealed partial class MessageItemViewModel : ObservableObject
{
    public Guid MessageId { get; }
    public ConversationKind ConversationKind { get; }
    public Guid SenderId { get; }
    public string SenderName { get; }
    public string SenderColorHex { get; }
    public string Text { get; }
    public bool IsOutgoing { get; }
    public DateTimeOffset TimestampUtc { get; }
    public string TimestampText { get; }
    public string? DateDividerText { get; }
    public bool ShowDateDivider => DateDividerText is not null;
    public bool ShowSenderName => ConversationKind == ConversationKind.Group && !IsOutgoing;

    [ObservableProperty] private MessageDeliveryState _deliveryState;

    public MessageItemViewModel(ChatMessage message, DateOnly? previousDate)
    {
        MessageId = message.MessageId;
        ConversationKind = message.ConversationKind;
        SenderId = message.SenderId;
        SenderName = string.IsNullOrWhiteSpace(message.SenderName) ? "Peer" : message.SenderName;
        SenderColorHex = UserProfile.PickAvatarColor(message.SenderId);
        Text = message.Text;
        IsOutgoing = message.IsOutgoing;
        TimestampUtc = message.TimestampUtc;
        _deliveryState = message.DeliveryState;

        var local = message.TimestampUtc.ToLocalTime();
        TimestampText = local.ToString("HH:mm");

        var date = DateOnly.FromDateTime(local.DateTime);
        if (previousDate != date)
        {
            var today = DateOnly.FromDateTime(DateTime.Now);
            DateDividerText = date == today
                ? "Сегодня"
                : date == today.AddDays(-1)
                    ? "Вчера"
                    : date.ToString("dd.MM.yyyy");
        }
    }
}
