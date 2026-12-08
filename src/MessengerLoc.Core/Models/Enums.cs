namespace MessengerLoc.Core.Models;

/// <summary>
/// Presence status of a peer in the local network.
/// </summary>
public enum PeerStatus
{
    Online = 0,
    Away = 1,
    Busy = 2,
    Offline = 3
}

/// <summary>
/// Kind of client UI running on a peer.
/// </summary>
public enum ClientKind
{
    Unknown = 0,
    Tui = 1,
    Gui = 2
}

/// <summary>
/// Kind of conversation (direct 1-on-1 or future group chat).
/// </summary>
public enum ConversationKind
{
    Direct = 0,
    Group = 1
}

/// <summary>
/// Visibility and discovery mode of a group conversation.
/// </summary>
public enum GroupKind
{
    Private = 0,
    PublicRoom = 1
}

/// <summary>
/// Delivery lifecycle state of an outgoing or incoming chat message.
/// </summary>
public enum MessageDeliveryState
{
    Sending = 0,
    Sent = 1,
    Delivered = 2,
    Read = 3,
    Failed = 4,
    Queued = 5
}

/// <summary>
/// Kind of queued outbound mutation awaiting peer delivery/acknowledgement.
/// </summary>
public enum PendingOpKind
{
    Send = 0,
    Edit = 1,
    Delete = 2
}
