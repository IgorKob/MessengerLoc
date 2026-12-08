using System.Collections.Concurrent;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Storage;

/// <summary>
/// Thread-safe in-memory implementation of <see cref="IMessageStore"/> used in tests.
/// </summary>
public sealed class InMemoryMessageStore : IMessageStore
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, List<ChatMessage>> _conversations = new();
    private readonly Dictionary<Guid, Guid> _messageToConversation = new();
    private readonly List<PendingDelivery> _pendingDeliveries = [];
    private readonly ConcurrentDictionary<Guid, PeerInfo> _knownPeers = new();
    private readonly ConcurrentDictionary<Guid, GroupConversation> _groups = new();

    public Task SaveMessageAsync(ChatMessage message, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_conversations.TryGetValue(message.ConversationId, out var list))
            {
                list = [];
                _conversations[message.ConversationId] = list;
            }

            var existingIndex = list.FindIndex(m => m.MessageId == message.MessageId);
            if (existingIndex < 0)
            {
                list.Add(message);
                _messageToConversation[message.MessageId] = message.ConversationId;
            }
            else
            {
                var current = list[existingIndex];
                if (IsStateAdvance(current.DeliveryState, message.DeliveryState))
                {
                    list[existingIndex] = current with { DeliveryState = message.DeliveryState };
                }
            }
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
                if (IsStateAdvance(current.DeliveryState, newState))
                {
                    list[idx] = current with { DeliveryState = newState };
                }
            }
        }

        return Task.CompletedTask;
    }

    public Task<ChatMessage?> GetMessageAsync(Guid messageId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_messageToConversation.TryGetValue(messageId, out var conversationId) &&
                _conversations.TryGetValue(conversationId, out var list))
            {
                return Task.FromResult(list.FirstOrDefault(m => m.MessageId == messageId));
            }

            return Task.FromResult<ChatMessage?>(null);
        }
    }

    public Task<bool> EditMessageAsync(
        Guid messageId,
        string newText,
        long editVersion,
        DateTimeOffset editedAtUtc,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_messageToConversation.TryGetValue(messageId, out var conversationId) ||
                !_conversations.TryGetValue(conversationId, out var list))
            {
                return Task.FromResult(false);
            }

            var idx = list.FindIndex(m => m.MessageId == messageId);
            if (idx < 0)
            {
                return Task.FromResult(false);
            }

            var current = list[idx];
            if (current.IsDeleted || editVersion <= current.EditVersion)
            {
                return Task.FromResult(false);
            }

            list[idx] = current with
            {
                Text = newText,
                EditVersion = editVersion,
                EditedAtUtc = editedAtUtc
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> DeleteMessageAsync(
        Guid messageId,
        DateTimeOffset deletedAtUtc,
        long? deleteVersion = null,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_messageToConversation.TryGetValue(messageId, out var conversationId) ||
                !_conversations.TryGetValue(conversationId, out var list))
            {
                return Task.FromResult(false);
            }

            var idx = list.FindIndex(m => m.MessageId == messageId);
            if (idx < 0)
            {
                return Task.FromResult(false);
            }

            var current = list[idx];
            var nextVer = Math.Max(current.EditVersion + 1, deleteVersion ?? current.EditVersion + 1);
            if (current.IsDeleted && nextVer <= current.EditVersion)
            {
                return Task.FromResult(false);
            }

            list[idx] = current with
            {
                Text = string.Empty,
                IsDeleted = true,
                DeletedAtUtc = deletedAtUtc,
                EditVersion = nextVer
            };
            return Task.FromResult(true);
        }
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

            var result = query.OrderBy(m => m.TimestampUtc).TakeLast(limit).ToArray();
            return Task.FromResult<IReadOnlyList<ChatMessage>>(result);
        }
    }

    public Task<IReadOnlyList<ChatMessage>> GetGroupSyncSnapshotAsync(
        Guid groupId,
        int limit = 200,
        CancellationToken cancellationToken = default) =>
        GetMessagesAsync(groupId, limit, null, cancellationToken);

    public Task<bool> ApplyReplicatedMessageAsync(
        ChatMessage incoming,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (!_conversations.TryGetValue(incoming.ConversationId, out var list))
            {
                list = [];
                _conversations[incoming.ConversationId] = list;
            }

            var idx = list.FindIndex(m => m.MessageId == incoming.MessageId);
            if (idx < 0)
            {
                list.Add(incoming);
                _messageToConversation[incoming.MessageId] = incoming.ConversationId;
                return Task.FromResult(true);
            }

            var current = list[idx];
            if (incoming.IsDeleted && (!current.IsDeleted || incoming.EditVersion > current.EditVersion))
            {
                list[idx] = current with
                {
                    Text = string.Empty,
                    IsDeleted = true,
                    DeletedAtUtc = incoming.DeletedAtUtc ?? DateTimeOffset.UtcNow,
                    EditVersion = Math.Max(current.EditVersion, incoming.EditVersion)
                };
                return Task.FromResult(true);
            }

            if (!current.IsDeleted && !incoming.IsDeleted && incoming.EditVersion > current.EditVersion)
            {
                list[idx] = current with
                {
                    Text = incoming.Text,
                    EditVersion = incoming.EditVersion,
                    EditedAtUtc = incoming.EditedAtUtc ?? DateTimeOffset.UtcNow
                };
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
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

    public Task EnqueuePendingDeliveryAsync(PendingDelivery item, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (item.OpKind == PendingOpKind.Edit)
            {
                _pendingDeliveries.RemoveAll(p =>
                    p.TargetPeerId == item.TargetPeerId &&
                    p.MessageId == item.MessageId &&
                    p.OpKind == PendingOpKind.Edit &&
                    p.Version <= item.Version);
            }
            else if (item.OpKind == PendingOpKind.Delete)
            {
                _pendingDeliveries.RemoveAll(p =>
                    p.TargetPeerId == item.TargetPeerId &&
                    p.MessageId == item.MessageId &&
                    p.OpKind is PendingOpKind.Edit or PendingOpKind.Delete);
            }
            else if (item.OpKind == PendingOpKind.Send)
            {
                if (_pendingDeliveries.Any(p =>
                    p.TargetPeerId == item.TargetPeerId &&
                    p.MessageId == item.MessageId &&
                    p.OpKind == PendingOpKind.Send))
                {
                    return Task.CompletedTask;
                }
            }

            _pendingDeliveries.Add(item);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PendingDelivery>> GetPendingDeliveriesForPeerAsync(
        Guid targetPeerId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            IReadOnlyList<PendingDelivery> items = _pendingDeliveries
                .Where(p => p.TargetPeerId == targetPeerId)
                .OrderBy(p => p.CreatedAtUtc)
                .ThenBy(p => (int)p.OpKind)
                .ToArray();
            return Task.FromResult(items);
        }
    }

    public Task RemovePendingDeliveryByMessageAsync(
        Guid targetPeerId,
        Guid messageId,
        PendingOpKind? opKind = null,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _pendingDeliveries.RemoveAll(p =>
                p.TargetPeerId == targetPeerId &&
                p.MessageId == messageId &&
                (!opKind.HasValue || p.OpKind == opKind.Value));
        }

        return Task.CompletedTask;
    }

    public Task RemovePendingDeliveryByOpIdAsync(Guid opId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _pendingDeliveries.RemoveAll(p => p.OpId == opId);
        }

        return Task.CompletedTask;
    }

    public Task RemovePendingDeliveriesForConversationAsync(
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _pendingDeliveries.RemoveAll(p => p.ConversationId == conversationId);
        }

        return Task.CompletedTask;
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

    private static bool IsStateAdvance(MessageDeliveryState current, MessageDeliveryState next)
    {
        if (current == next) return false;
        if (current == MessageDeliveryState.Sending && next == MessageDeliveryState.Queued) return true;
        if (current is MessageDeliveryState.Sending or MessageDeliveryState.Queued && next == MessageDeliveryState.Failed) return true;
        var currentRank = current == MessageDeliveryState.Queued ? 0 : (int)current;
        var nextRank = next == MessageDeliveryState.Queued ? 0 : (int)next;
        return current != MessageDeliveryState.Failed && next != MessageDeliveryState.Failed && nextRank > currentRank;
    }
}
