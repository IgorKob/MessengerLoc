namespace MessengerLoc.Core.Models;

/// <summary>
/// Represents a single message inside a direct or group conversation.
/// </summary>
public sealed record ChatMessage
{
    public required Guid MessageId { get; init; }

    /// <summary>
    /// For Direct conversations this equals the remote peer's PeerId;
    /// for Group conversations this equals the GroupId.
    /// </summary>
    public required Guid ConversationId { get; init; }

    public ConversationKind ConversationKind { get; init; } = ConversationKind.Direct;
    public required Guid SenderId { get; init; }
    public string? SenderName { get; init; }
    public bool IsOutgoing { get; init; }
    public required string Text { get; init; }
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public MessageDeliveryState DeliveryState { get; init; } = MessageDeliveryState.Sending;
    public long EditVersion { get; init; }
    public DateTimeOffset? EditedAtUtc { get; init; }
    public bool IsDeleted { get; init; }
    public DateTimeOffset? DeletedAtUtc { get; init; }
}

/// <summary>
/// Persistent outbound delivery/mutation entry targeting a specific peer.
/// </summary>
public sealed record PendingDelivery
{
    public required Guid OpId { get; init; }
    public required Guid TargetPeerId { get; init; }
    public required Guid ConversationId { get; init; }
    public required Guid MessageId { get; init; }
    public PendingOpKind OpKind { get; init; }
    public byte PacketType { get; init; }
    public required byte[] Payload { get; init; }
    public long Version { get; init; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}
