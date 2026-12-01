namespace MessengerLoc.Core.Models;

/// <summary>
/// Represents a serverless P2P group chat or open LAN room.
/// </summary>
public sealed record GroupConversation
{
    public required Guid GroupId { get; init; }
    public required string Title { get; init; }
    public GroupKind Kind { get; init; } = GroupKind.Private;
    public long Version { get; init; } = 1;
    public string AvatarColorHex { get; init; } = "#CBA6F7";
    public IReadOnlyList<Guid> MemberIds { get; init; } = [];
    public IReadOnlyDictionary<Guid, string> MemberNames { get; init; } = new Dictionary<Guid, string>();
    public int UnreadCount { get; init; }
    public string? LastMessagePreview { get; init; }
    public DateTimeOffset? LastMessageAtUtc { get; init; }
    public IReadOnlyList<string> TypingMembers { get; init; } = [];
    public bool IsJoined { get; init; } = true;
}
