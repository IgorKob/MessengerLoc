using System.Net;

namespace MessengerLoc.Core.Models;

/// <summary>
/// Immutable snapshot of a discovered or known peer in the LAN.
/// </summary>
public sealed record PeerInfo
{
    public required Guid PeerId { get; init; }
    public required string DisplayName { get; init; }
    public required IPEndPoint EndPoint { get; init; }
    public PeerStatus Status { get; init; } = PeerStatus.Online;
    public string StatusText { get; init; } = string.Empty;
    public ClientKind ClientKind { get; init; } = ClientKind.Unknown;
    public string AvatarColorHex { get; init; } = "#89B4FA";
    public DateTimeOffset LastSeenUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool IsTyping { get; init; }
    public int UnreadCount { get; init; }
    public string? LastMessagePreview { get; init; }
    public DateTimeOffset? LastMessageAtUtc { get; init; }
}
