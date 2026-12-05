namespace MessengerLoc.Core.Protocol;

/// <summary>
/// Wire frame packet identifiers for direct TCP transport.
/// Ranges 0x10..0x13 and 0x20..0x24 are reserved for Phase 2 (file transfer) and Phase 3 (group chats).
/// </summary>
public enum PacketType : byte
{
    Handshake = 0x01,
    ChatMessage = 0x02,
    MessageAck = 0x03,
    TypingIndicator = 0x04,
    StatusUpdate = 0x05,
    Ping = 0x06,
    Pong = 0x07,

    // Phase 2: File Transfer
    FileOffer = 0x10,
    FileAccept = 0x11,
    FileChunk = 0x12,
    FileComplete = 0x13,

    // Phase 3: Group Chats & LAN Rooms
    GroupInvite = 0x20,
    GroupMemberSync = 0x21,
    GroupChatMessage = 0x22,
    GroupTyping = 0x23,
    GroupMessageAck = 0x24
}
