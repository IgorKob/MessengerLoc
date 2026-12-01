namespace MessengerLoc.Core.Models;

/// <summary>
/// Represents a single message inside a direct or group conversation.
/// </summary>
public sealed record ChatMessage
{
    public required Guid MessageId { get; init; }

    /// <summary>
    /// For Direct conversations this equals the remote peer's PeerId;
    /// for Group conversations (Phase 3) this equals the GroupId.
    /// </summary>
    public required Guid ConversationId { get; init; }

    public ConversationKind ConversationKind { get; init; } = ConversationKind.Direct;
    public required Guid SenderId { get; init; }
    public string? SenderName { get; init; }
    public bool IsOutgoing { get; init; }
    public required string Text { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public MessageDeliveryState DeliveryState { get; init; } = MessageDeliveryState.Sending;
}
