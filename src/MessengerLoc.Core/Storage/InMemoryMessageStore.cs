using System.Collections.Concurrent;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Storage;

/// <summary>
/// Thread-safe in-memory implementation of <see cref="IMessageStore"/> for Phase 1.
/// </summary>
public sealed class InMemoryMessageStore : IMessageStore
{
    private readonly ConcurrentDictionary<Guid, List<ChatMessage>> _conversations = new();
    private readonly ConcurrentDictionary<Guid, Guid> _messageToConversation = new();
    private readonly ConcurrentDictionary<Guid, PeerInfo> _knownPeers = new();
    private readonly ConcurrentDictionary<Guid, GroupConversation> _groups = new();
    private readonly Lock _lock = new();

    public Task SaveMessageAsync(ChatMessage message, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var list = _conversations.GetOrAdd(message.ConversationId, _ => []);
            var existingIdx = list.FindIndex(m => m.MessageId == message.MessageId);
            if (existingIdx >= 0)
            {
                list[existingIdx] = message;
            }
            else
            {
                list.Add(message);
                list.Sort((a, b) => a.TimestampUtc.CompareTo(b.TimestampUtc));
            }

            _messageToConversation[message.MessageId] = message.ConversationId;
        }

        return Task.CompletedTask;
    }

    public Task UpdateDeliveryStateAsync(
        Guid messageId,
        MessageDeliveryState newState,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_messageToConversation.TryGetValue(messageId, out var conversationId) ||
                !_conversations.TryGetValue(conversationId, out var list))
            {
                return Task.CompletedTask;
            }

            var idx = list.FindIndex(m => m.MessageId == messageId);
            if (idx >= 0)
            {
                var current = list[idx];
                if (((int)newState > (int)current.DeliveryState && current.DeliveryState != MessageDeliveryState.Failed) ||
                    (current.DeliveryState == MessageDeliveryState.Sending && newState == MessageDeliveryState.Failed))
                {
                    list[idx] = current with { DeliveryState = newState };
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        Guid conversationId,
        int limit = 200,
        DateTimeOffset? beforeUtc = null,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_conversations.TryGetValue(conversationId, out var list))
            {
                return Task.FromResult<IReadOnlyList<ChatMessage>>([]);
            }

            IEnumerable<ChatMessage> query = list;
            if (beforeUtc.HasValue)
            {
                query = query.Where(m => m.TimestampUtc < beforeUtc.Value);
            }

            var result = query.TakeLast(limit).ToArray();
            return Task.FromResult<IReadOnlyList<ChatMessage>>(result);
        }
    }

    public Task<IReadOnlyList<ChatMessage>> MarkConversationReadAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_conversations.TryGetValue(conversationId, out var list))
            {
                return Task.FromResult<IReadOnlyList<ChatMessage>>([]);
            }

            var newlyRead = new List<ChatMessage>();
            for (var i = 0; i < list.Count; i++)
            {
                var msg = list[i];
                if (!msg.IsOutgoing && msg.DeliveryState != MessageDeliveryState.Read)
                {
                    var updated = msg with { DeliveryState = MessageDeliveryState.Read };
                    list[i] = updated;
                    newlyRead.Add(updated);
                }
            }

            return Task.FromResult<IReadOnlyList<ChatMessage>>(newlyRead);
        }
    }

    public Task UpsertKnownPeerAsync(PeerInfo peer, CancellationToken cancellationToken = default)
    {
        _knownPeers[peer.PeerId] = peer;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PeerInfo>> GetKnownPeersAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<PeerInfo> peers = _knownPeers.Values.ToArray();
        return Task.FromResult(peers);
    }

    public Task UpsertGroupAsync(GroupConversation group, CancellationToken cancellationToken = default)
    {
        _groups[group.GroupId] = group;
        return Task.CompletedTask;
    }

    public Task DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        _groups.TryRemove(groupId, out _);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<GroupConversation>> GetGroupsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<GroupConversation> groups = _groups.Values.ToArray();
        return Task.FromResult(groups);
    }
}
