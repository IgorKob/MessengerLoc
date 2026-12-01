using System.Text.Json;
using System.Text.Json.Serialization;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Protocol;

public enum BeaconKind
{
    Announce = 0,
    Goodbye = 1
}

public sealed record PeerBeacon
{
    public const int CurrentProtocolVersion = 1;

    public int ProtocolVersion { get; init; } = CurrentProtocolVersion;
    public BeaconKind Kind { get; init; } = BeaconKind.Announce;
    public Guid PeerId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public int TcpPort { get; init; }
    public PeerStatus Status { get; init; } = PeerStatus.Online;
    public string StatusText { get; init; } = string.Empty;
    public ClientKind ClientKind { get; init; } = ClientKind.Unknown;
    public string AvatarColorHex { get; init; } = "#89B4FA";
}

public sealed record HandshakePayload
{
    public int ProtocolVersion { get; init; } = PeerBeacon.CurrentProtocolVersion;
    public Guid PeerId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public int ListeningPort { get; init; }
    public PeerStatus Status { get; init; } = PeerStatus.Online;
    public string StatusText { get; init; } = string.Empty;
    public ClientKind ClientKind { get; init; } = ClientKind.Unknown;
    public string AvatarColorHex { get; init; } = "#89B4FA";
}

public sealed record ChatMessagePayload
{
    public Guid MessageId { get; init; }
    public Guid ConversationId { get; init; }
    public ConversationKind ConversationKind { get; init; } = ConversationKind.Direct;
    public Guid SenderId { get; init; }
    public string Text { get; init; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; init; }
}

public sealed record MessageAckPayload
{
    public Guid MessageId { get; init; }
    public Guid ConversationId { get; init; }
    public MessageDeliveryState DeliveryState { get; init; }
}

public sealed record TypingPayload
{
    public Guid ConversationId { get; init; }
    public bool IsTyping { get; init; }
}

public sealed record StatusPayload
{
    public string DisplayName { get; init; } = string.Empty;
    public PeerStatus Status { get; init; }
    public string StatusText { get; init; } = string.Empty;
}

public static class WireJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Bytes) =>
        JsonSerializer.Deserialize<T>(utf8Bytes, Options);
}
