using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Storage;

/// <summary>
/// Abstraction for persisting chat history, peer metadata, message mutations, and outbound delivery queues.
/// </summary>
public interface IMessageStore
{
    Task SaveMessageAsync(ChatMessage message, CancellationToken cancellationToken = default);

    Task UpdateDeliveryStateAsync(
        Guid messageId,
        MessageDeliveryState newState,
        CancellationToken cancellationToken = default);

    Task<ChatMessage?> GetMessageAsync(Guid messageId, CancellationToken cancellationToken = default);

    Task<bool> EditMessageAsync(
        Guid messageId,
        string newText,
        long editVersion,
        DateTimeOffset editedAtUtc,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteMessageAsync(
        Guid messageId,
        DateTimeOffset deletedAtUtc,
        long? deleteVersion = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        Guid conversationId,
        int limit = 200,
        DateTimeOffset? beforeUtc = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChatMessage>> GetGroupSyncSnapshotAsync(
        Guid groupId,
        int limit = 200,
        CancellationToken cancellationToken = default);

    Task<bool> ApplyReplicatedMessageAsync(
        ChatMessage incoming,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChatMessage>> MarkConversationReadAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task EnqueuePendingDeliveryAsync(PendingDelivery item, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PendingDelivery>> GetPendingDeliveriesForPeerAsync(
        Guid targetPeerId,
        CancellationToken cancellationToken = default);

    Task RemovePendingDeliveryByMessageAsync(
        Guid targetPeerId,
        Guid messageId,
        PendingOpKind? opKind = null,
        CancellationToken cancellationToken = default);

    Task RemovePendingDeliveryByOpIdAsync(Guid opId, CancellationToken cancellationToken = default);

    Task RemovePendingDeliveriesForConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task UpsertKnownPeerAsync(PeerInfo peer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PeerInfo>> GetKnownPeersAsync(CancellationToken cancellationToken = default);

    Task UpsertGroupAsync(GroupConversation group, CancellationToken cancellationToken = default);

    Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GroupConversation>> GetGroupsAsync(CancellationToken cancellationToken = default);
}
