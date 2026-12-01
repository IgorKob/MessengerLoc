using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Storage;

/// <summary>
/// Abstraction for persisting chat history and known peer metadata.
/// Phase 1 uses <see cref="InMemoryMessageStore"/>; Phase 2 plugs in SQLite without changing UI/Network layers.
/// </summary>
public interface IMessageStore
{
    Task SaveMessageAsync(ChatMessage message, CancellationToken cancellationToken = default);

    Task UpdateDeliveryStateAsync(
        Guid messageId,
        MessageDeliveryState newState,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        Guid conversationId,
        int limit = 200,
        DateTimeOffset? beforeUtc = null,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ChatMessage>> MarkConversationReadAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default);

    Task UpsertKnownPeerAsync(PeerInfo peer, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PeerInfo>> GetKnownPeersAsync(CancellationToken cancellationToken = default);

    Task UpsertGroupAsync(GroupConversation group, CancellationToken cancellationToken = default);

    Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<GroupConversation>> GetGroupsAsync(CancellationToken cancellationToken = default);
}
