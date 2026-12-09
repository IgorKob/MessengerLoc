using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Protocol;

public enum BeaconKind
{
    Announce = 0,
    Goodbye = 1
}

public sealed record PublicRoomBeacon
{
    public Guid GroupId { get; init; }
    public string Title { get; init; } = string.Empty;
    public long Version { get; init; } = 1;
    public string AvatarColorHex { get; init; } = "#CBA6F7";
    public int MemberCount { get; init; }
    public List<Guid> MemberIds { get; init; } = [];
    public Dictionary<Guid, string> MemberNames { get; init; } = new();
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
    public List<PublicRoomBeacon>? PublicRooms { get; init; }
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

public sealed record GroupSyncPayload
{
    public Guid GroupId { get; init; }
    public string Title { get; init; } = string.Empty;
    public GroupKind Kind { get; init; } = GroupKind.Private;
    public long Version { get; init; } = 1;
    public string AvatarColorHex { get; init; } = "#CBA6F7";
    public List<Guid> MemberIds { get; init; } = [];
    public Dictionary<Guid, string> MemberNames { get; init; } = new();
}

public sealed record GroupChatMessagePayload
{
    public Guid MessageId { get; init; }
    public Guid GroupId { get; init; }
    public Guid SenderId { get; init; }
    public string SenderName { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; init; }
}

public sealed record GroupTypingPayload
{
    public Guid GroupId { get; init; }
    public Guid SenderId { get; init; }
    public string SenderName { get; init; } = string.Empty;
    public bool IsTyping { get; init; }
}

public sealed record MessageEditPayload
{
    public Guid OpId { get; init; }
    public Guid MessageId { get; init; }
    public Guid ConversationId { get; init; }
    public ConversationKind ConversationKind { get; init; } = ConversationKind.Direct;
    public Guid SenderId { get; init; }
    public string NewText { get; init; } = string.Empty;
    public long EditVersion { get; init; }
    public DateTimeOffset EditedAtUtc { get; init; }
}

public sealed record MessageDeletePayload
{
    public Guid OpId { get; init; }
    public Guid MessageId { get; init; }
    public Guid ConversationId { get; init; }
    public ConversationKind ConversationKind { get; init; } = ConversationKind.Direct;
    public Guid SenderId { get; init; }
    public long Version { get; init; }
    public DateTimeOffset DeletedAtUtc { get; init; }
}

public sealed record MutationAckPayload
{
    public Guid OpId { get; init; }
    public Guid MessageId { get; init; }
    public long Version { get; init; }
}

public sealed record GroupHistoryDigestEntry
{
    public Guid MessageId { get; init; }
    public long EditVersion { get; init; }
    public bool IsDeleted { get; init; }
}

public sealed record GroupHistoryDigestPayload
{
    public Guid GroupId { get; init; }
    public List<GroupHistoryDigestEntry> Entries { get; init; } = [];
}

public sealed record GroupHistoryPullRequestPayload
{
    public Guid GroupId { get; init; }
    public List<Guid> MessageIds { get; init; } = [];
}

public sealed record GroupHistoryEntry
{
    public Guid MessageId { get; init; }
    public Guid GroupId { get; init; }
    public Guid SenderId { get; init; }
    public string SenderName { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; init; }
    public long EditVersion { get; init; }
    public DateTimeOffset? EditedAtUtc { get; init; }
    public bool IsDeleted { get; init; }
    public DateTimeOffset? DeletedAtUtc { get; init; }
}

public sealed record GroupHistoryBatchPayload
{
    public Guid GroupId { get; init; }
    public List<GroupHistoryEntry> Messages { get; init; } = [];
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PublicRoomBeacon))]
[JsonSerializable(typeof(PeerBeacon))]
[JsonSerializable(typeof(HandshakePayload))]
[JsonSerializable(typeof(ChatMessagePayload))]
[JsonSerializable(typeof(MessageAckPayload))]
[JsonSerializable(typeof(TypingPayload))]
[JsonSerializable(typeof(StatusPayload))]
[JsonSerializable(typeof(GroupSyncPayload))]
[JsonSerializable(typeof(GroupChatMessagePayload))]
[JsonSerializable(typeof(GroupTypingPayload))]
[JsonSerializable(typeof(MessageEditPayload))]
[JsonSerializable(typeof(MessageDeletePayload))]
[JsonSerializable(typeof(MutationAckPayload))]
[JsonSerializable(typeof(GroupHistoryDigestEntry))]
[JsonSerializable(typeof(GroupHistoryDigestPayload))]
[JsonSerializable(typeof(GroupHistoryPullRequestPayload))]
[JsonSerializable(typeof(GroupHistoryEntry))]
[JsonSerializable(typeof(GroupHistoryBatchPayload))]
internal sealed partial class MessengerWireJsonContext : JsonSerializerContext;

public static class WireJson
{
    public static JsonSerializerOptions Options => MessengerWireJsonContext.Default.Options;

    public static byte[] Serialize<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, GetTypeInfo<T>());

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Bytes) =>
        JsonSerializer.Deserialize(utf8Bytes, GetTypeInfo<T>());

    private static JsonTypeInfo<T> GetTypeInfo<T>() =>
        (JsonTypeInfo<T>)(MessengerWireJsonContext.Default.GetTypeInfo(typeof(T))
            ?? throw new InvalidOperationException($"Type '{typeof(T).FullName}' is not registered for AOT JSON serialization."));
}
