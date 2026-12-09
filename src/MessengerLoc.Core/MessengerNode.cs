using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Network;
using MessengerLoc.Core.Protocol;
using MessengerLoc.Core.Storage;

namespace MessengerLoc.Core;

/// <summary>
/// High-level facade coordinating P2P LAN discovery, direct TCP messaging, presence, and message storage.
/// </summary>
public sealed class MessengerNode : IAsyncDisposable
{
    private static readonly TimeSpan PeerPresenceTtl = TimeSpan.FromSeconds(7);

    private readonly LaunchOptions _options;
    private readonly ClientKind _clientKind;
    private readonly IProfileStore _profileStore;
    private readonly IMessageStore _messageStore;
    private readonly PeerRegistry _registry = new();
    private readonly GroupRegistry _groupRegistry = new();
    private readonly ConcurrentDictionary<Guid, byte> _leftGroups = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _flushLocks = new();
    private readonly CancellationTokenSource _cts = new();

    private UdpPeerDiscovery? _discovery;
    private TcpPeerTransport? _transport;
    private Task? _watchdogTask;
    private Guid? _activeConversationId;
    private int _disposeState;

    public UserProfile Profile { get; private set; } = new();
    public int ListeningPort => _transport?.ListeningPort ?? 0;
    public IPAddress LocalAddress { get; private set; } = IPAddress.Loopback;

    public event Action<PeerInfo>? PeerUpdated;
    public event Action<GroupConversation>? GroupUpdated;
    public event Action<Guid>? GroupRemoved;
    public event Action? PublicRoomsChanged;
    public event Action<ChatMessage>? MessageReceived;
    public event Action<ChatMessage>? MessageUpdated;
    public event Action<Guid, MessageDeliveryState>? MessageStateChanged;
    public event Action<Guid, bool>? TypingChanged;
    public event Action<UserProfile>? ProfileChanged;
    public event Action<string>? NetworkLog;

    public MessengerNode(
        LaunchOptions options,
        ClientKind clientKind,
        IProfileStore? profileStore = null,
        IMessageStore? messageStore = null)
    {
        _options = options;
        _clientKind = clientKind;
        _profileStore = profileStore ?? new JsonProfileStore();
        _messageStore = messageStore ?? SqliteMessageStore.ForProfileSlot(options.ProfileSlot);
    }

    public async Task StartAsync(bool enableUdpDiscovery = true, CancellationToken cancellationToken = default)
    {
        Profile = await _profileStore.LoadOrCreateAsync(
            _options.ProfileSlot,
            _options.DisplayNameOverride,
            cancellationToken).ConfigureAwait(false);

        var knownPeers = await _messageStore.GetKnownPeersAsync(cancellationToken).ConfigureAwait(false);
        _registry.SeedKnownPeers(knownPeers);

        var savedGroups = await _messageStore.GetGroupsAsync(cancellationToken).ConfigureAwait(false);
        _groupRegistry.SeedGroups(savedGroups);

        LocalAddress = ResolveLocalIPv4Address();

        _transport = new TcpPeerTransport(
            _options.TcpPort,
            BuildHandshakePayload,
            HandleHandshake,
            HandleIncomingFrameAsync,
            EmitLog);
        _transport.Start();

        if (enableUdpDiscovery)
        {
            _discovery = new UdpPeerDiscovery(
                _options.DiscoveryPort,
                BuildBeacon,
                HandleBeacon,
                EmitLog);
            try
            {
                _discovery.Start();
            }
            catch
            {
                await _transport.DisposeAsync().ConfigureAwait(false);
                _transport = null;
                throw;
            }
        }

        _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
        ProfileChanged?.Invoke(Profile);
        EmitLog($"Node started as '{Profile.DisplayName}' ({Profile.PeerId.ToString("N")[..8]}) on {LocalAddress}:{ListeningPort}");
    }

    public IReadOnlyList<PeerInfo> GetPeers() => _registry.GetSnapshot();

    public PeerInfo? GetPeer(Guid peerId) => _registry.TryGet(peerId, out var peer) ? peer : null;

    public IReadOnlyList<GroupConversation> GetGroups() => _groupRegistry.GetSnapshot();

    public GroupConversation? GetGroup(Guid groupId) => _groupRegistry.TryGet(groupId, out var group) ? group : null;

    public IReadOnlyList<GroupConversation> GetAvailablePublicRooms() => _groupRegistry.GetDiscoveredPublicRooms();

    public Task<IReadOnlyList<ChatMessage>> GetConversationMessagesAsync(
        Guid conversationId,
        int limit = 200,
        CancellationToken cancellationToken = default) =>
        _messageStore.GetMessagesAsync(conversationId, limit, null, cancellationToken);

    public void SetActiveConversation(Guid? conversationId)
    {
        _activeConversationId = conversationId;
    }

    public async Task MarkConversationReadAsync(Guid conversationId, CancellationToken cancellationToken = default)
    {
        if (_groupRegistry.TryGet(conversationId, out _))
        {
            var clearedGroup = _groupRegistry.ClearUnread(conversationId);
            if (clearedGroup is not null)
            {
                GroupUpdated?.Invoke(clearedGroup);
            }

            var groupNewlyRead = await _messageStore.MarkConversationReadAsync(conversationId, cancellationToken).ConfigureAwait(false);
            if (groupNewlyRead.Count == 0 || _transport is null)
            {
                return;
            }

            var failedSenders = new HashSet<Guid>();
            foreach (var msg in groupNewlyRead)
            {
                if (failedSenders.Contains(msg.SenderId))
                {
                    continue;
                }

                if (_registry.TryGet(msg.SenderId, out var sender) && sender is not null && sender.Status != PeerStatus.Offline)
                {
                    var ack = WireJson.Serialize(new MessageAckPayload
                    {
                        MessageId = msg.MessageId,
                        ConversationId = conversationId,
                        DeliveryState = MessageDeliveryState.Read
                    });
                    if (!await _transport.SendAsync(sender, PacketType.GroupMessageAck, ack, cancellationToken).ConfigureAwait(false))
                    {
                        failedSenders.Add(msg.SenderId);
                    }
                }
            }

            return;
        }

        var cleared = _registry.ClearUnread(conversationId);
        if (cleared is not null)
        {
            PeerUpdated?.Invoke(cleared);
        }

        var newlyRead = await _messageStore.MarkConversationReadAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (newlyRead.Count == 0 || _transport is null || !_registry.TryGet(conversationId, out var peer) || peer is null)
        {
            return;
        }

        if (peer.Status == PeerStatus.Offline)
        {
            return;
        }

        foreach (var msg in newlyRead)
        {
            var ack = WireJson.Serialize(new MessageAckPayload
            {
                MessageId = msg.MessageId,
                ConversationId = Profile.PeerId,
                DeliveryState = MessageDeliveryState.Read
            });
            var sent = await _transport.SendAsync(peer, PacketType.MessageAck, ack, cancellationToken).ConfigureAwait(false);
            if (!sent)
            {
                break;
            }
        }
    }

    public async Task<ChatMessage> SendMessageAsync(
        Guid peerId,
        string text,
        CancellationToken cancellationToken = default)
    {
        var trimmed = text.TrimEnd();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Message text cannot be empty.", nameof(text));
        }

        var message = new ChatMessage
        {
            MessageId = Guid.NewGuid(),
            ConversationId = peerId,
            ConversationKind = ConversationKind.Direct,
            SenderId = Profile.PeerId,
            SenderName = Profile.DisplayName,
            IsOutgoing = true,
            Text = trimmed,
            TimestampUtc = DateTimeOffset.UtcNow,
            DeliveryState = MessageDeliveryState.Sending
        };

        await _messageStore.SaveMessageAsync(message, cancellationToken).ConfigureAwait(false);

        var previewUpdated = _registry.RecordMessagePreview(peerId, trimmed, message.TimestampUtc, incrementUnread: false);
        if (previewUpdated is not null)
        {
            PeerUpdated?.Invoke(previewUpdated);
        }

        MessageReceived?.Invoke(message);

        var payload = WireJson.Serialize(new ChatMessagePayload
        {
            MessageId = message.MessageId,
            ConversationId = Profile.PeerId,
            ConversationKind = ConversationKind.Direct,
            SenderId = Profile.PeerId,
            Text = trimmed,
            TimestampUtc = message.TimestampUtc
        });

        await _messageStore.EnqueuePendingDeliveryAsync(new PendingDelivery
        {
            OpId = Guid.NewGuid(),
            TargetPeerId = peerId,
            ConversationId = peerId,
            MessageId = message.MessageId,
            OpKind = PendingOpKind.Send,
            PacketType = (byte)PacketType.ChatMessage,
            Payload = payload,
            Version = 0,
            CreatedAtUtc = message.TimestampUtc
        }, cancellationToken).ConfigureAwait(false);

        if (_transport is null || !_registry.TryGet(peerId, out var peer) || peer is null || peer.Status == PeerStatus.Offline)
        {
            await UpdateMessageStateAsync(message.MessageId, MessageDeliveryState.Queued, cancellationToken)
                .ConfigureAwait(false);
            return message with { DeliveryState = MessageDeliveryState.Queued };
        }

        bool sent;
        try
        {
            sent = await _transport.SendAsync(peer, PacketType.ChatMessage, payload, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await UpdateMessageStateAsync(message.MessageId, MessageDeliveryState.Queued, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }

        var nextState = sent ? MessageDeliveryState.Sent : MessageDeliveryState.Queued;
        await UpdateMessageStateAsync(message.MessageId, nextState, cancellationToken).ConfigureAwait(false);

        return message with { DeliveryState = nextState };
    }

    public async Task<ChatMessage?> EditMessageAsync(
        Guid messageId,
        string newText,
        CancellationToken cancellationToken = default)
    {
        var trimmed = newText.TrimEnd();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Edited message text cannot be empty.", nameof(newText));
        }

        var existing = await _messageStore.GetMessageAsync(messageId, cancellationToken).ConfigureAwait(false);
        if (existing is null || !existing.IsOutgoing || existing.SenderId != Profile.PeerId || existing.IsDeleted)
        {
            return null;
        }

        var nextVersion = existing.EditVersion + 1;
        var editedAt = DateTimeOffset.UtcNow;
        var applied = await _messageStore.EditMessageAsync(messageId, trimmed, nextVersion, editedAt, cancellationToken)
            .ConfigureAwait(false);
        if (!applied)
        {
            return null;
        }

        var updated = existing with
        {
            Text = trimmed,
            EditVersion = nextVersion,
            EditedAtUtc = editedAt
        };
        MessageUpdated?.Invoke(updated);
        await RefreshConversationPreviewIfLatestAsync(updated, cancellationToken).ConfigureAwait(false);

        var targets = GetConversationRecipients(updated.ConversationId, updated.ConversationKind);
        var wireConvId = updated.ConversationKind == ConversationKind.Group ? updated.ConversationId : Profile.PeerId;

        var sendTasks = new List<Task>();
        foreach (var targetId in targets)
        {
            var opId = Guid.NewGuid();
            var payload = WireJson.Serialize(new MessageEditPayload
            {
                OpId = opId,
                MessageId = updated.MessageId,
                ConversationId = wireConvId,
                ConversationKind = updated.ConversationKind,
                SenderId = Profile.PeerId,
                NewText = trimmed,
                EditVersion = nextVersion,
                EditedAtUtc = editedAt
            });

            await _messageStore.EnqueuePendingDeliveryAsync(new PendingDelivery
            {
                OpId = opId,
                TargetPeerId = targetId,
                ConversationId = updated.ConversationId,
                MessageId = updated.MessageId,
                OpKind = PendingOpKind.Edit,
                PacketType = (byte)PacketType.MessageEdit,
                Payload = payload,
                Version = nextVersion,
                CreatedAtUtc = editedAt
            }, cancellationToken).ConfigureAwait(false);

            if (_transport is not null &&
                _registry.TryGet(targetId, out var targetPeer) &&
                targetPeer is not null &&
                targetPeer.Status != PeerStatus.Offline)
            {
                sendTasks.Add(_transport.SendAsync(targetPeer, PacketType.MessageEdit, payload, cancellationToken));
            }
        }

        if (sendTasks.Count > 0)
        {
            await Task.WhenAll(sendTasks).ConfigureAwait(false);
        }

        return updated;
    }

    public async Task<ChatMessage?> DeleteMessageAsync(
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var existing = await _messageStore.GetMessageAsync(messageId, cancellationToken).ConfigureAwait(false);
        if (existing is null || !existing.IsOutgoing || existing.SenderId != Profile.PeerId || existing.IsDeleted)
        {
            return null;
        }

        var nextVersion = existing.EditVersion + 1;
        var deletedAt = DateTimeOffset.UtcNow;
        var applied = await _messageStore.DeleteMessageAsync(messageId, deletedAt, nextVersion, cancellationToken)
            .ConfigureAwait(false);
        if (!applied)
        {
            return null;
        }

        var updated = existing with
        {
            Text = string.Empty,
            IsDeleted = true,
            DeletedAtUtc = deletedAt,
            EditVersion = nextVersion
        };
        MessageUpdated?.Invoke(updated);
        await RefreshConversationPreviewIfLatestAsync(updated, cancellationToken).ConfigureAwait(false);

        var targets = GetConversationRecipients(updated.ConversationId, updated.ConversationKind);
        var wireConvId = updated.ConversationKind == ConversationKind.Group ? updated.ConversationId : Profile.PeerId;

        var sendTasks = new List<Task>();
        foreach (var targetId in targets)
        {
            var opId = Guid.NewGuid();
            var payload = WireJson.Serialize(new MessageDeletePayload
            {
                OpId = opId,
                MessageId = updated.MessageId,
                ConversationId = wireConvId,
                ConversationKind = updated.ConversationKind,
                SenderId = Profile.PeerId,
                Version = nextVersion,
                DeletedAtUtc = deletedAt
            });

            await _messageStore.EnqueuePendingDeliveryAsync(new PendingDelivery
            {
                OpId = opId,
                TargetPeerId = targetId,
                ConversationId = updated.ConversationId,
                MessageId = updated.MessageId,
                OpKind = PendingOpKind.Delete,
                PacketType = (byte)PacketType.MessageDelete,
                Payload = payload,
                Version = nextVersion,
                CreatedAtUtc = deletedAt
            }, cancellationToken).ConfigureAwait(false);

            if (_transport is not null &&
                _registry.TryGet(targetId, out var targetPeer) &&
                targetPeer is not null &&
                targetPeer.Status != PeerStatus.Offline)
            {
                sendTasks.Add(_transport.SendAsync(targetPeer, PacketType.MessageDelete, payload, cancellationToken));
            }
        }

        if (sendTasks.Count > 0)
        {
            await Task.WhenAll(sendTasks).ConfigureAwait(false);
        }

        return updated;
    }

    public async Task SendTypingAsync(Guid peerId, bool isTyping, CancellationToken cancellationToken = default)
    {
        if (_transport is null || !_registry.TryGet(peerId, out var peer) || peer is null || peer.Status == PeerStatus.Offline)
        {
            return;
        }

        var payload = WireJson.Serialize(new TypingPayload
        {
            ConversationId = Profile.PeerId,
            IsTyping = isTyping
        });

        await _transport.SendAsync(peer, PacketType.TypingIndicator, payload, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateProfileAsync(
        string displayName,
        PeerStatus status,
        string? statusText,
        CancellationToken cancellationToken = default)
    {
        var normalizedName = string.IsNullOrWhiteSpace(displayName)
            ? Profile.DisplayName
            : displayName.Trim();

        Profile = Profile with
        {
            DisplayName = normalizedName,
            Status = status == PeerStatus.Offline ? PeerStatus.Online : status,
            StatusText = statusText?.Trim() ?? string.Empty
        };

        await _profileStore.SaveAsync(_options.ProfileSlot, Profile, cancellationToken).ConfigureAwait(false);
        ProfileChanged?.Invoke(Profile);

        _discovery?.TriggerAnnounce();

        if (_transport is not null)
        {
            var payload = WireJson.Serialize(new StatusPayload
            {
                DisplayName = Profile.DisplayName,
                Status = Profile.Status,
                StatusText = Profile.StatusText
            });
            using var broadcastCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            broadcastCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            try
            {
                await _transport.BroadcastToConnectedAsync(PacketType.StatusUpdate, payload, broadcastCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Best-effort status broadcast timed out.
            }
        }
    }

    public async Task<GroupConversation> CreateGroupAsync(
        string title,
        GroupKind kind,
        IReadOnlyCollection<Guid> memberIds,
        CancellationToken cancellationToken = default)
    {
        var normalizedTitle = string.IsNullOrWhiteSpace(title) ? "Новая группа" : title.Trim();
        var groupId = Guid.NewGuid();
        var members = new HashSet<Guid>(memberIds) { Profile.PeerId };
        var names = new Dictionary<Guid, string> { [Profile.PeerId] = Profile.DisplayName };

        foreach (var id in members)
        {
            if (id != Profile.PeerId && _registry.TryGet(id, out var peer) && peer is not null)
            {
                names[id] = peer.DisplayName;
            }
        }

        var group = new GroupConversation
        {
            GroupId = groupId,
            Title = normalizedTitle,
            Kind = kind,
            Version = 1,
            AvatarColorHex = UserProfile.PickAvatarColor(groupId),
            MemberIds = [.. members],
            MemberNames = names,
            IsJoined = true
        };

        _leftGroups.TryRemove(groupId, out _);
        var saved = _groupRegistry.UpsertGroup(group);
        await _messageStore.UpsertGroupAsync(saved, cancellationToken).ConfigureAwait(false);
        GroupUpdated?.Invoke(saved);

        if (kind == GroupKind.PublicRoom)
        {
            PublicRoomsChanged?.Invoke();
            _discovery?.TriggerAnnounce();
        }

        await BroadcastGroupSyncAsync(saved, PacketType.GroupInvite, cancellationToken).ConfigureAwait(false);
        EmitLog($"Created {kind} group '{saved.Title}' with {saved.MemberIds.Count} members");
        return saved;
    }

    public async Task<GroupConversation?> JoinPublicRoomAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        if (_groupRegistry.TryGet(groupId, out var existing))
        {
            return existing;
        }

        var room = _groupRegistry.GetDiscoveredPublicRooms().FirstOrDefault(r => r.GroupId == groupId);
        if (room is null)
        {
            return null;
        }

        var members = new HashSet<Guid>(room.MemberIds) { Profile.PeerId };
        var names = new Dictionary<Guid, string>(room.MemberNames)
        {
            [Profile.PeerId] = Profile.DisplayName
        };

        var joined = room with
        {
            Version = room.Version + 1,
            MemberIds = [.. members],
            MemberNames = names,
            IsJoined = true
        };

        _leftGroups.TryRemove(groupId, out _);
        var saved = _groupRegistry.UpsertGroup(joined);
        await _messageStore.UpsertGroupAsync(saved, cancellationToken).ConfigureAwait(false);
        GroupUpdated?.Invoke(saved);
        PublicRoomsChanged?.Invoke();
        _discovery?.TriggerAnnounce();

        await BroadcastGroupSyncAsync(saved, PacketType.GroupMemberSync, cancellationToken).ConfigureAwait(false);
        EmitLog($"Joined public LAN room '{saved.Title}'");
        return saved;
    }

    public async Task LeaveGroupAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        if (!_groupRegistry.TryGet(groupId, out var group) || group is null)
        {
            return;
        }

        var remainingMembers = group.MemberIds.Where(id => id != Profile.PeerId).ToList();
        var updatedNames = new Dictionary<Guid, string>(group.MemberNames);
        updatedNames.Remove(Profile.PeerId);

        var leftSync = group with
        {
            Version = group.Version + 1,
            MemberIds = remainingMembers,
            MemberNames = updatedNames,
            IsJoined = false
        };

        _leftGroups.TryAdd(groupId, 0);
        _groupRegistry.RemoveGroup(groupId);
        await _messageStore.RemovePendingDeliveriesForConversationAsync(groupId, CancellationToken.None).ConfigureAwait(false);
        await _messageStore.DeleteGroupAsync(groupId, cancellationToken).ConfigureAwait(false);
        GroupRemoved?.Invoke(groupId);

        if (group.Kind == GroupKind.PublicRoom)
        {
            PublicRoomsChanged?.Invoke();
            _discovery?.TriggerAnnounce();
        }

        await BroadcastGroupSyncAsync(leftSync, PacketType.GroupMemberSync, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChatMessage> SendGroupMessageAsync(
        Guid groupId,
        string text,
        CancellationToken cancellationToken = default)
    {
        var trimmed = text.TrimEnd();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("Message text cannot be empty.", nameof(text));
        }

        if (!_groupRegistry.TryGet(groupId, out var group) || group is null)
        {
            throw new InvalidOperationException($"Group {groupId} not found.");
        }

        var message = new ChatMessage
        {
            MessageId = Guid.NewGuid(),
            ConversationId = groupId,
            ConversationKind = ConversationKind.Group,
            SenderId = Profile.PeerId,
            SenderName = Profile.DisplayName,
            IsOutgoing = true,
            Text = trimmed,
            TimestampUtc = DateTimeOffset.UtcNow,
            DeliveryState = MessageDeliveryState.Sending
        };

        await _messageStore.SaveMessageAsync(message, cancellationToken).ConfigureAwait(false);

        var updatedGroup = _groupRegistry.RecordMessagePreview(groupId, $"Вы: {trimmed}", message.TimestampUtc, incrementUnread: false);
        if (updatedGroup is not null)
        {
            GroupUpdated?.Invoke(updatedGroup);
        }

        MessageReceived?.Invoke(message);

        var recipients = group.MemberIds.Where(id => id != Profile.PeerId).ToList();
        if (recipients.Count == 0)
        {
            await UpdateMessageStateAsync(message.MessageId, MessageDeliveryState.Sent, cancellationToken).ConfigureAwait(false);
            return message with { DeliveryState = MessageDeliveryState.Sent };
        }

        var payload = WireJson.Serialize(new GroupChatMessagePayload
        {
            MessageId = message.MessageId,
            GroupId = groupId,
            SenderId = Profile.PeerId,
            SenderName = Profile.DisplayName,
            Text = trimmed,
            TimestampUtc = message.TimestampUtc
        });

        foreach (var recipientId in recipients)
        {
            await _messageStore.EnqueuePendingDeliveryAsync(new PendingDelivery
            {
                OpId = Guid.NewGuid(),
                TargetPeerId = recipientId,
                ConversationId = groupId,
                MessageId = message.MessageId,
                OpKind = PendingOpKind.Send,
                PacketType = (byte)PacketType.GroupChatMessage,
                Payload = payload,
                Version = 0,
                CreatedAtUtc = message.TimestampUtc
            }, cancellationToken).ConfigureAwait(false);
        }

        if (_transport is null)
        {
            await UpdateMessageStateAsync(message.MessageId, MessageDeliveryState.Queued, cancellationToken).ConfigureAwait(false);
            return message with { DeliveryState = MessageDeliveryState.Queued };
        }

        var sendTasks = recipients.Select(async recipientId =>
        {
            if (_registry.TryGet(recipientId, out var peer) && peer is not null && peer.Status != PeerStatus.Offline)
            {
                return await _transport.SendAsync(peer, PacketType.GroupChatMessage, payload, cancellationToken)
                    .ConfigureAwait(false);
            }

            return false;
        });

        bool[] results;
        try
        {
            results = await Task.WhenAll(sendTasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await UpdateMessageStateAsync(message.MessageId, MessageDeliveryState.Queued, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }

        var nextState = results.Any(ok => ok) ? MessageDeliveryState.Sent : MessageDeliveryState.Queued;
        await UpdateMessageStateAsync(message.MessageId, nextState, cancellationToken).ConfigureAwait(false);

        return message with { DeliveryState = nextState };
    }

    public async Task SendGroupTypingAsync(Guid groupId, bool isTyping, CancellationToken cancellationToken = default)
    {
        if (_transport is null || !_groupRegistry.TryGet(groupId, out var group) || group is null)
        {
            return;
        }

        var payload = WireJson.Serialize(new GroupTypingPayload
        {
            GroupId = groupId,
            SenderId = Profile.PeerId,
            SenderName = Profile.DisplayName,
            IsTyping = isTyping
        });

        var tasks = group.MemberIds
            .Where(id => id != Profile.PeerId)
            .Select(async id =>
            {
                if (_registry.TryGet(id, out var peer) && peer is not null && peer.Status != PeerStatus.Offline)
                {
                    await _transport.SendAsync(peer, PacketType.GroupTyping, payload, cancellationToken)
                        .ConfigureAwait(false);
                }
            });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Allows adding or updating a peer explicitly (useful for direct IP connect or integration tests without UDP).
    /// </summary>
    public PeerInfo RegisterDirectPeer(PeerInfo peer)
    {
        _registry.TryGet(peer.PeerId, out var prev);
        var updated = _registry.UpsertFromBeacon(
            new PeerBeacon
            {
                PeerId = peer.PeerId,
                DisplayName = peer.DisplayName,
                TcpPort = peer.EndPoint.Port,
                Status = peer.Status,
                StatusText = peer.StatusText,
                ClientKind = peer.ClientKind,
                AvatarColorHex = peer.AvatarColorHex
            },
            peer.EndPoint.Address,
            DateTimeOffset.UtcNow);

        if (peer.Status == PeerStatus.Offline)
        {
            updated = _registry.MarkGoodbye(peer.PeerId) ?? updated with { Status = PeerStatus.Offline };
        }

        PersistPeerIfChanged(prev, updated);
        PeerUpdated?.Invoke(updated);
        if (updated.Status != PeerStatus.Offline &&
            updated.EndPoint.Port > 0 &&
            (prev is null || prev.Status == PeerStatus.Offline))
        {
            SchedulePeerCatchUp(updated.PeerId, includeGroupMemberSync: true, includeGroupDigest: true);
        }
        return updated;
    }

    private PeerBeacon BuildBeacon(BeaconKind kind)
    {
        List<PublicRoomBeacon>? publicRooms = null;
        if (kind == BeaconKind.Announce)
        {
            var rooms = _groupRegistry.GetSnapshot()
                .Where(g => g.Kind == GroupKind.PublicRoom && g.IsJoined)
                .Select(g => new PublicRoomBeacon
                {
                    GroupId = g.GroupId,
                    Title = g.Title,
                    Version = g.Version,
                    AvatarColorHex = g.AvatarColorHex,
                    MemberCount = g.MemberIds.Count,
                    MemberIds = [.. g.MemberIds],
                    MemberNames = new Dictionary<Guid, string>(g.MemberNames)
                })
                .ToList();

            if (rooms.Count > 0)
            {
                publicRooms = rooms;
            }
        }

        return new PeerBeacon
        {
            Kind = kind,
            PeerId = Profile.PeerId,
            DisplayName = Profile.DisplayName,
            TcpPort = ListeningPort,
            Status = kind == BeaconKind.Goodbye ? PeerStatus.Offline : Profile.Status,
            StatusText = Profile.StatusText,
            ClientKind = _clientKind,
            AvatarColorHex = Profile.AvatarColorHex,
            PublicRooms = publicRooms
        };
    }

    private HandshakePayload BuildHandshakePayload() => new()
    {
        PeerId = Profile.PeerId,
        DisplayName = Profile.DisplayName,
        ListeningPort = ListeningPort,
        Status = Profile.Status,
        StatusText = Profile.StatusText,
        ClientKind = _clientKind,
        AvatarColorHex = Profile.AvatarColorHex
    };

    private void HandleBeacon(PeerBeacon beacon, IPAddress sourceIp)
    {
        if (beacon.PeerId == Profile.PeerId)
        {
            return;
        }

        if (beacon.Kind == BeaconKind.Goodbye)
        {
            var offlinePeer = _registry.MarkGoodbye(beacon.PeerId);
            if (offlinePeer is not null)
            {
                PeerUpdated?.Invoke(offlinePeer);
                EmitLog($"Peer '{offlinePeer.DisplayName}' went offline (Goodbye)");
            }

            return;
        }

        var existed = _registry.TryGet(beacon.PeerId, out var prev);
        var updated = _registry.UpsertFromBeacon(beacon, sourceIp, DateTimeOffset.UtcNow);
        PersistPeerIfChanged(prev, updated);
        PeerUpdated?.Invoke(updated);

        if (beacon.PublicRooms is { Count: > 0 })
        {
            foreach (var roomBeacon in beacon.PublicRooms)
            {
                if (_groupRegistry.TryGet(roomBeacon.GroupId, out var joined) &&
                    joined is not null &&
                    roomBeacon.Version > joined.Version)
                {
                    var mergedMembers = new HashSet<Guid>(roomBeacon.MemberIds) { Profile.PeerId };
                    var mergedNames = new Dictionary<Guid, string>(roomBeacon.MemberNames)
                    {
                        [Profile.PeerId] = Profile.DisplayName
                    };
                    var merged = _groupRegistry.UpsertGroup(new GroupConversation
                    {
                        GroupId = roomBeacon.GroupId,
                        Title = roomBeacon.Title,
                        Kind = GroupKind.PublicRoom,
                        Version = roomBeacon.Version,
                        AvatarColorHex = roomBeacon.AvatarColorHex,
                        MemberIds = [.. mergedMembers],
                        MemberNames = mergedNames,
                        IsJoined = true
                    });
                    RunStorageBackground(ct => _messageStore.UpsertGroupAsync(merged, ct));
                    GroupUpdated?.Invoke(merged);
                }
            }

            if (_groupRegistry.RecordDiscoveredPublicRooms(beacon.PublicRooms, DateTimeOffset.UtcNow))
            {
                PublicRoomsChanged?.Invoke();
            }
        }

        if (!existed || prev?.Status == PeerStatus.Offline)
        {
            EmitLog($"Discovered peer '{updated.DisplayName}' [{updated.ClientKind}] at {updated.EndPoint}");
            if (updated.EndPoint.Port > 0)
            {
                SchedulePeerCatchUp(updated.PeerId, includeGroupMemberSync: true, includeGroupDigest: true);
            }
        }
    }

    private void HandleHandshake(HandshakePayload handshake, IPAddress sourceIp)
    {
        if (handshake.PeerId == Profile.PeerId)
        {
            return;
        }

        _registry.TryGet(handshake.PeerId, out var prev);
        var updated = _registry.UpsertFromHandshake(handshake, sourceIp, DateTimeOffset.UtcNow);
        PersistPeerIfChanged(prev, updated);
        PeerUpdated?.Invoke(updated);

        SchedulePeerCatchUp(updated.PeerId, includeGroupMemberSync: true, includeGroupDigest: true);
    }

    private void SchedulePeerCatchUp(Guid peerId, bool includeGroupMemberSync, bool includeGroupDigest)
    {
        if (_cts.IsCancellationRequested || _transport is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            var gate = _flushLocks.GetOrAdd(peerId, _ => new SemaphoreSlim(1, 1));
            try
            {
                await Task.Delay(25, _cts.Token).ConfigureAwait(false);
                if (!await gate.WaitAsync(0, _cts.Token).ConfigureAwait(false))
                {
                    return;
                }

                try
                {
                    if (_transport is null ||
                        _cts.IsCancellationRequested ||
                        !_registry.TryGet(peerId, out var peer) ||
                        peer is null ||
                        peer.Status == PeerStatus.Offline ||
                        peer.EndPoint.Port <= 0)
                    {
                        return;
                    }

                    if (includeGroupMemberSync)
                    {
                        foreach (var group in _groupRegistry.GetSnapshot())
                        {
                            if (group.MemberIds.Contains(peerId))
                            {
                                var payload = WireJson.Serialize(ToSyncPayload(group));
                                await _transport.SendAsync(peer, PacketType.GroupMemberSync, payload, _cts.Token)
                                    .ConfigureAwait(false);
                            }
                        }
                    }

                    await FlushPendingDeliveriesAsync(peer, _cts.Token).ConfigureAwait(false);

                    if (includeGroupDigest)
                    {
                        foreach (var group in _groupRegistry.GetSnapshot())
                        {
                            if (group.MemberIds.Contains(peerId))
                            {
                                await SendGroupHistoryDigestAsync(peer, group.GroupId, _cts.Token)
                                    .ConfigureAwait(false);
                            }
                        }
                    }
                }
                finally
                {
                    gate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                // Node shutting down.
            }
            catch (Exception ex)
            {
                EmitLog($"Peer catch-up sync failed for {peerId}: {ex.Message}");
            }
        });
    }

    private async Task FlushPendingDeliveriesAsync(PeerInfo peer, CancellationToken ct)
    {
        if (_transport is null)
        {
            return;
        }

        var pending = await _messageStore.GetPendingDeliveriesForPeerAsync(peer.PeerId, ct).ConfigureAwait(false);
        foreach (var item in pending)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (_leftGroups.ContainsKey(item.ConversationId))
            {
                await _messageStore.RemovePendingDeliveryByOpIdAsync(item.OpId, CancellationToken.None)
                    .ConfigureAwait(false);
                continue;
            }

            var sent = await _transport.SendAsync(peer, (PacketType)item.PacketType, item.Payload, ct)
                .ConfigureAwait(false);
            if (!sent)
            {
                break;
            }

            if (item.OpKind == PendingOpKind.Send)
            {
                await UpdateMessageStateAsync(item.MessageId, MessageDeliveryState.Sent, ct)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task SendGroupHistoryDigestAsync(PeerInfo peer, Guid groupId, CancellationToken ct)
    {
        if (_transport is null)
        {
            return;
        }

        var snapshot = await _messageStore.GetGroupSyncSnapshotAsync(groupId, 200, ct).ConfigureAwait(false);
        if (snapshot.Count == 0)
        {
            return;
        }

        var entries = snapshot.Select(m => new GroupHistoryDigestEntry
        {
            MessageId = m.MessageId,
            EditVersion = m.EditVersion,
            IsDeleted = m.IsDeleted
        }).ToList();

        var payload = WireJson.Serialize(new GroupHistoryDigestPayload
        {
            GroupId = groupId,
            Entries = entries
        });

        await _transport.SendAsync(peer, PacketType.GroupHistoryDigest, payload, ct).ConfigureAwait(false);
    }

    private IReadOnlyList<Guid> GetConversationRecipients(Guid conversationId, ConversationKind kind)
    {
        if (kind == ConversationKind.Direct)
        {
            return conversationId == Profile.PeerId ? [] : [conversationId];
        }

        if (_groupRegistry.TryGet(conversationId, out var group) && group is not null)
        {
            return group.MemberIds.Where(id => id != Profile.PeerId).ToArray();
        }

        return [];
    }

    private async Task RefreshConversationPreviewIfLatestAsync(ChatMessage message, CancellationToken ct)
    {
        var latest = (await _messageStore.GetMessagesAsync(message.ConversationId, 1, null, ct).ConfigureAwait(false))
            .LastOrDefault();
        if (latest is null || latest.MessageId != message.MessageId)
        {
            return;
        }

        var previewBody = message.IsDeleted ? "Сообщение удалено" : message.Text;
        if (message.ConversationKind == ConversationKind.Direct)
        {
            var updatedPeer = _registry.RecordMessagePreview(
                message.ConversationId,
                previewBody,
                message.TimestampUtc,
                incrementUnread: false);
            if (updatedPeer is not null)
            {
                PeerUpdated?.Invoke(updatedPeer);
            }
        }
        else
        {
            var senderLabel = message.IsOutgoing ? "Вы" : (message.SenderName ?? "Peer");
            var updatedGroup = _groupRegistry.RecordMessagePreview(
                message.ConversationId,
                $"{senderLabel}: {previewBody}",
                message.TimestampUtc,
                incrementUnread: false);
            if (updatedGroup is not null)
            {
                GroupUpdated?.Invoke(updatedGroup);
            }
        }
    }

    private void PersistPeerIfChanged(PeerInfo? prev, PeerInfo updated)
    {
        if (prev is null ||
            prev.Status == PeerStatus.Offline ||
            prev.DisplayName != updated.DisplayName ||
            !Equals(prev.EndPoint, updated.EndPoint) ||
            prev.StatusText != updated.StatusText ||
            prev.ClientKind != updated.ClientKind ||
            prev.AvatarColorHex != updated.AvatarColorHex)
        {
            RunStorageBackground(ct => _messageStore.UpsertKnownPeerAsync(updated, ct));
        }
    }

    private void RunStorageBackground(Func<CancellationToken, Task> work)
    {
        if (_cts.IsCancellationRequested)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await work(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Node shutting down.
            }
            catch (Exception ex)
            {
                EmitLog($"Storage background write skipped: {ex.Message}");
            }
        });
    }

    private void SendAckBestEffort(PeerInfo peer, PacketType ackPacketType, MessageAckPayload payloadDto)
    {
        if (_transport is null || _cts.IsCancellationRequested)
        {
            return;
        }

        var ack = WireJson.Serialize(payloadDto);
        _ = Task.Run(async () =>
        {
            try
            {
                using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                ackCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                await _transport.SendAsync(peer, ackPacketType, ack, ackCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Best-effort ACK timeout/shutdown.
            }
            catch (Exception ex)
            {
                EmitLog($"ACK send skipped: {ex.Message}");
            }
        });
    }

    private async Task HandleIncomingFrameAsync(Guid remotePeerId, WireFrame frame)
    {
        switch (frame.Type)
        {
            case PacketType.ChatMessage:
            {
                var dto = WireJson.Deserialize<ChatMessagePayload>(frame.Payload);
                if (dto is null)
                {
                    return;
                }

                var isActiveChat = _activeConversationId == remotePeerId;
                var state = isActiveChat ? MessageDeliveryState.Read : MessageDeliveryState.Delivered;
                var senderPeer = GetPeer(remotePeerId);
                var existingMsg = await _messageStore.GetMessageAsync(dto.MessageId).ConfigureAwait(false);

                var msg = new ChatMessage
                {
                    MessageId = dto.MessageId,
                    ConversationId = remotePeerId,
                    ConversationKind = dto.ConversationKind,
                    SenderId = remotePeerId,
                    SenderName = senderPeer?.DisplayName ?? "Peer",
                    IsOutgoing = false,
                    Text = dto.Text,
                    TimestampUtc = dto.TimestampUtc,
                    DeliveryState = state
                };

                await _messageStore.SaveMessageAsync(msg).ConfigureAwait(false);
                if (existingMsg is null)
                {
                    var updatedPeer = _registry.RecordMessagePreview(
                        remotePeerId,
                        dto.Text,
                        dto.TimestampUtc,
                        incrementUnread: !isActiveChat);

                    if (updatedPeer is not null)
                    {
                        PeerUpdated?.Invoke(updatedPeer);
                    }

                    MessageReceived?.Invoke(msg);
                }

                if (senderPeer is not null)
                {
                    SendAckBestEffort(senderPeer, PacketType.MessageAck, new MessageAckPayload
                    {
                        MessageId = dto.MessageId,
                        ConversationId = Profile.PeerId,
                        DeliveryState = state
                    });
                }

                break;
            }

            case PacketType.MessageAck:
            {
                var dto = WireJson.Deserialize<MessageAckPayload>(frame.Payload);
                if (dto is null)
                {
                    return;
                }

                await _messageStore.RemovePendingDeliveryByMessageAsync(
                    remotePeerId,
                    dto.MessageId,
                    PendingOpKind.Send,
                    CancellationToken.None).ConfigureAwait(false);
                await ApplyRemoteAckAsync(dto.ConversationId, dto.MessageId, dto.DeliveryState).ConfigureAwait(false);
                break;
            }

            case PacketType.MessageEdit:
            {
                var dto = WireJson.Deserialize<MessageEditPayload>(frame.Payload);
                if (dto is null || dto.MessageId == Guid.Empty || dto.SenderId != remotePeerId)
                {
                    return;
                }

                var existing = await _messageStore.GetMessageAsync(dto.MessageId).ConfigureAwait(false);
                if (existing is not null && existing.SenderId == remotePeerId)
                {
                    var applied = await _messageStore.EditMessageAsync(
                        dto.MessageId,
                        dto.NewText,
                        dto.EditVersion,
                        dto.EditedAtUtc).ConfigureAwait(false);
                    if (applied)
                    {
                        var updated = existing with
                        {
                            Text = dto.NewText,
                            EditVersion = dto.EditVersion,
                            EditedAtUtc = dto.EditedAtUtc
                        };
                        MessageUpdated?.Invoke(updated);
                        await RefreshConversationPreviewIfLatestAsync(updated, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }

                if (GetPeer(remotePeerId) is { } senderPeer)
                {
                    SendMutationAckBestEffort(senderPeer, dto.OpId, dto.MessageId, dto.EditVersion);
                }

                break;
            }

            case PacketType.MessageDelete:
            {
                var dto = WireJson.Deserialize<MessageDeletePayload>(frame.Payload);
                if (dto is null || dto.MessageId == Guid.Empty || dto.SenderId != remotePeerId)
                {
                    return;
                }

                var existing = await _messageStore.GetMessageAsync(dto.MessageId).ConfigureAwait(false);
                if (existing is not null && existing.SenderId == remotePeerId)
                {
                    var applied = await _messageStore.DeleteMessageAsync(
                        dto.MessageId,
                        dto.DeletedAtUtc,
                        dto.Version).ConfigureAwait(false);
                    if (applied)
                    {
                        var updated = existing with
                        {
                            Text = string.Empty,
                            IsDeleted = true,
                            DeletedAtUtc = dto.DeletedAtUtc,
                            EditVersion = Math.Max(existing.EditVersion + 1, dto.Version)
                        };
                        MessageUpdated?.Invoke(updated);
                        await RefreshConversationPreviewIfLatestAsync(updated, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }

                if (GetPeer(remotePeerId) is { } senderPeer)
                {
                    SendMutationAckBestEffort(senderPeer, dto.OpId, dto.MessageId, dto.Version);
                }

                break;
            }

            case PacketType.MutationAck:
            {
                var dto = WireJson.Deserialize<MutationAckPayload>(frame.Payload);
                if (dto is null || dto.OpId == Guid.Empty)
                {
                    return;
                }

                await _messageStore.RemovePendingDeliveryByOpIdAsync(dto.OpId, CancellationToken.None)
                    .ConfigureAwait(false);
                break;
            }

            case PacketType.TypingIndicator:
            {
                var dto = WireJson.Deserialize<TypingPayload>(frame.Payload);
                if (dto is null)
                {
                    return;
                }

                var updatedPeer = _registry.SetTyping(remotePeerId, dto.IsTyping);
                if (updatedPeer is not null)
                {
                    PeerUpdated?.Invoke(updatedPeer);
                }

                TypingChanged?.Invoke(remotePeerId, dto.IsTyping);
                break;
            }

            case PacketType.StatusUpdate:
            {
                var dto = WireJson.Deserialize<StatusPayload>(frame.Payload);
                if (dto is null)
                {
                    return;
                }

                var updatedPeer = _registry.UpdateStatus(remotePeerId, dto, DateTimeOffset.UtcNow);
                if (updatedPeer is not null)
                {
                    RunStorageBackground(ct => _messageStore.UpsertKnownPeerAsync(updatedPeer, ct));
                    PeerUpdated?.Invoke(updatedPeer);
                }

                break;
            }

            case PacketType.GroupInvite:
            case PacketType.GroupMemberSync:
            {
                var dto = WireJson.Deserialize<GroupSyncPayload>(frame.Payload);
                if (dto is null || dto.GroupId == Guid.Empty)
                {
                    return;
                }

                // Ignore syncs for groups we are no longer a member of, or stale syncs for a left group.
                if (!dto.MemberIds.Contains(Profile.PeerId))
                {
                    return;
                }

                if (frame.Type == PacketType.GroupInvite)
                {
                    _leftGroups.TryRemove(dto.GroupId, out _);
                }
                else if (_leftGroups.ContainsKey(dto.GroupId))
                {
                    return;
                }

                var incoming = new GroupConversation
                {
                    GroupId = dto.GroupId,
                    Title = string.IsNullOrWhiteSpace(dto.Title) ? "Группа" : dto.Title.Trim(),
                    Kind = dto.Kind,
                    Version = dto.Version,
                    AvatarColorHex = string.IsNullOrWhiteSpace(dto.AvatarColorHex)
                        ? UserProfile.PickAvatarColor(dto.GroupId)
                        : dto.AvatarColorHex,
                    MemberIds = dto.MemberIds,
                    MemberNames = dto.MemberNames ?? new Dictionary<Guid, string>(),
                    IsJoined = true
                };

                var saved = _groupRegistry.UpsertGroup(incoming);
                await _messageStore.UpsertGroupAsync(saved).ConfigureAwait(false);
                GroupUpdated?.Invoke(saved);

                if (dto.Kind == GroupKind.PublicRoom)
                {
                    PublicRoomsChanged?.Invoke();
                }

                break;
            }

            case PacketType.GroupChatMessage:
            {
                var dto = WireJson.Deserialize<GroupChatMessagePayload>(frame.Payload);
                if (dto is null || dto.GroupId == Guid.Empty)
                {
                    return;
                }

                var senderPeer = GetPeer(remotePeerId);
                var senderName = string.IsNullOrWhiteSpace(dto.SenderName)
                    ? senderPeer?.DisplayName ?? "Peer"
                    : dto.SenderName;

                if (!_groupRegistry.TryGet(dto.GroupId, out _))
                {
                    if (_leftGroups.ContainsKey(dto.GroupId))
                    {
                        return;
                    }

                    var stub = _groupRegistry.UpsertGroup(new GroupConversation
                    {
                        GroupId = dto.GroupId,
                        Title = $"Group ({senderName})",
                        Kind = GroupKind.Private,
                        Version = 1,
                        AvatarColorHex = UserProfile.PickAvatarColor(dto.GroupId),
                        MemberIds = [Profile.PeerId, dto.SenderId],
                        MemberNames = new Dictionary<Guid, string>
                        {
                            [Profile.PeerId] = Profile.DisplayName,
                            [dto.SenderId] = senderName
                        },
                        IsJoined = true
                    });
                    await _messageStore.UpsertGroupAsync(stub).ConfigureAwait(false);
                    GroupUpdated?.Invoke(stub);
                }

                var isActiveChat = _activeConversationId == dto.GroupId;
                var state = isActiveChat ? MessageDeliveryState.Read : MessageDeliveryState.Delivered;
                var existingMsg = await _messageStore.GetMessageAsync(dto.MessageId).ConfigureAwait(false);

                var msg = new ChatMessage
                {
                    MessageId = dto.MessageId,
                    ConversationId = dto.GroupId,
                    ConversationKind = ConversationKind.Group,
                    SenderId = dto.SenderId,
                    SenderName = senderName,
                    IsOutgoing = false,
                    Text = dto.Text,
                    TimestampUtc = dto.TimestampUtc,
                    DeliveryState = state
                };

                await _messageStore.SaveMessageAsync(msg).ConfigureAwait(false);

                if (existingMsg is null)
                {
                    _groupRegistry.SetTyping(dto.GroupId, dto.SenderId, senderName, false, DateTimeOffset.UtcNow);
                    var updatedGroup = _groupRegistry.RecordMessagePreview(
                        dto.GroupId,
                        $"{senderName}: {dto.Text}",
                        dto.TimestampUtc,
                        incrementUnread: !isActiveChat);

                    if (updatedGroup is not null)
                    {
                        GroupUpdated?.Invoke(updatedGroup);
                    }

                    MessageReceived?.Invoke(msg);
                }

                if (senderPeer is not null)
                {
                    SendAckBestEffort(senderPeer, PacketType.GroupMessageAck, new MessageAckPayload
                    {
                        MessageId = dto.MessageId,
                        ConversationId = dto.GroupId,
                        DeliveryState = state
                    });
                }

                break;
            }

            case PacketType.GroupTyping:
            {
                var dto = WireJson.Deserialize<GroupTypingPayload>(frame.Payload);
                if (dto is null || dto.GroupId == Guid.Empty)
                {
                    return;
                }

                var senderName = string.IsNullOrWhiteSpace(dto.SenderName)
                    ? GetPeer(remotePeerId)?.DisplayName ?? "Peer"
                    : dto.SenderName;
                var updatedGroup = _groupRegistry.SetTyping(
                    dto.GroupId,
                    dto.SenderId,
                    senderName,
                    dto.IsTyping,
                    DateTimeOffset.UtcNow);
                if (updatedGroup is not null)
                {
                    GroupUpdated?.Invoke(updatedGroup);
                }

                break;
            }

            case PacketType.GroupMessageAck:
            {
                var dto = WireJson.Deserialize<MessageAckPayload>(frame.Payload);
                if (dto is null)
                {
                    return;
                }

                await _messageStore.RemovePendingDeliveryByMessageAsync(
                    remotePeerId,
                    dto.MessageId,
                    PendingOpKind.Send,
                    CancellationToken.None).ConfigureAwait(false);
                await ApplyRemoteAckAsync(dto.ConversationId, dto.MessageId, dto.DeliveryState).ConfigureAwait(false);
                break;
            }

            case PacketType.GroupHistoryDigest:
            {
                var dto = WireJson.Deserialize<GroupHistoryDigestPayload>(frame.Payload);
                if (dto is null ||
                    dto.GroupId == Guid.Empty ||
                    dto.Entries.Count == 0 ||
                    _leftGroups.ContainsKey(dto.GroupId) ||
                    !_groupRegistry.TryGet(dto.GroupId, out _))
                {
                    return;
                }

                var localSnapshot = await _messageStore.GetGroupSyncSnapshotAsync(dto.GroupId, 200).ConfigureAwait(false);
                var localMap = localSnapshot.ToDictionary(m => m.MessageId);
                var neededIds = new List<Guid>();

                foreach (var entry in dto.Entries)
                {
                    if (entry.MessageId == Guid.Empty)
                    {
                        continue;
                    }

                    if (!localMap.TryGetValue(entry.MessageId, out var local) ||
                        (entry.IsDeleted && !local.IsDeleted) ||
                        entry.EditVersion > local.EditVersion)
                    {
                        neededIds.Add(entry.MessageId);
                    }
                }

                if (neededIds.Count > 0 && _transport is not null && GetPeer(remotePeerId) is { } requesterPeer)
                {
                    var reqPayload = WireJson.Serialize(new GroupHistoryPullRequestPayload
                    {
                        GroupId = dto.GroupId,
                        MessageIds = neededIds
                    });
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var syncCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                            syncCts.CancelAfter(TimeSpan.FromMilliseconds(2000));
                            await _transport.SendAsync(requesterPeer, PacketType.GroupHistoryPullRequest, reqPayload, syncCts.Token)
                                .ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort pull request.
                        }
                    });
                }

                break;
            }

            case PacketType.GroupHistoryPullRequest:
            {
                var dto = WireJson.Deserialize<GroupHistoryPullRequestPayload>(frame.Payload);
                if (dto is null ||
                    dto.GroupId == Guid.Empty ||
                    dto.MessageIds.Count == 0 ||
                    _leftGroups.ContainsKey(dto.GroupId) ||
                    !_groupRegistry.TryGet(dto.GroupId, out _) ||
                    _transport is null ||
                    GetPeer(remotePeerId) is not { } pullPeer)
                {
                    return;
                }

                var batchEntries = new List<GroupHistoryEntry>();
                foreach (var msgId in dto.MessageIds.Distinct().Take(200))
                {
                    var stored = await _messageStore.GetMessageAsync(msgId).ConfigureAwait(false);
                    if (stored is null || stored.ConversationId != dto.GroupId)
                    {
                        continue;
                    }

                    batchEntries.Add(new GroupHistoryEntry
                    {
                        MessageId = stored.MessageId,
                        GroupId = stored.ConversationId,
                        SenderId = stored.SenderId,
                        SenderName = stored.SenderName ?? "Peer",
                        Text = stored.Text,
                        TimestampUtc = stored.TimestampUtc,
                        EditVersion = stored.EditVersion,
                        EditedAtUtc = stored.EditedAtUtc,
                        IsDeleted = stored.IsDeleted,
                        DeletedAtUtc = stored.DeletedAtUtc
                    });
                }

                if (batchEntries.Count > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                            batchCts.CancelAfter(TimeSpan.FromSeconds(4));
                            for (var offset = 0; offset < batchEntries.Count; offset += 50)
                            {
                                var chunk = batchEntries.GetRange(offset, Math.Min(50, batchEntries.Count - offset));
                                var payload = WireJson.Serialize(new GroupHistoryBatchPayload
                                {
                                    GroupId = dto.GroupId,
                                    Messages = chunk
                                });
                                await _transport.SendAsync(pullPeer, PacketType.GroupHistoryBatch, payload, batchCts.Token)
                                    .ConfigureAwait(false);
                            }
                        }
                        catch
                        {
                            // Best-effort history replication batch.
                        }
                    });
                }

                break;
            }

            case PacketType.GroupHistoryBatch:
            {
                var dto = WireJson.Deserialize<GroupHistoryBatchPayload>(frame.Payload);
                if (dto is null ||
                    dto.GroupId == Guid.Empty ||
                    dto.Messages.Count == 0 ||
                    _leftGroups.ContainsKey(dto.GroupId) ||
                    !_groupRegistry.TryGet(dto.GroupId, out _))
                {
                    return;
                }

                var isActiveChat = _activeConversationId == dto.GroupId;
                foreach (var entry in dto.Messages.OrderBy(m => m.TimestampUtc))
                {
                    if (entry.MessageId == Guid.Empty)
                    {
                        continue;
                    }

                    var existing = await _messageStore.GetMessageAsync(entry.MessageId).ConfigureAwait(false);
                    var isMine = entry.SenderId == Profile.PeerId;
                    var replicated = new ChatMessage
                    {
                        MessageId = entry.MessageId,
                        ConversationId = dto.GroupId,
                        ConversationKind = ConversationKind.Group,
                        SenderId = entry.SenderId,
                        SenderName = string.IsNullOrWhiteSpace(entry.SenderName) ? "Peer" : entry.SenderName,
                        IsOutgoing = isMine,
                        Text = entry.IsDeleted ? string.Empty : entry.Text,
                        TimestampUtc = entry.TimestampUtc,
                        DeliveryState = isMine
                            ? MessageDeliveryState.Sent
                            : (isActiveChat ? MessageDeliveryState.Read : MessageDeliveryState.Delivered),
                        EditVersion = entry.EditVersion,
                        EditedAtUtc = entry.EditedAtUtc,
                        IsDeleted = entry.IsDeleted,
                        DeletedAtUtc = entry.DeletedAtUtc
                    };

                    var changed = await _messageStore.ApplyReplicatedMessageAsync(replicated).ConfigureAwait(false);
                    if (!changed)
                    {
                        continue;
                    }

                    if (existing is null)
                    {
                        var senderLabel = isMine ? "Вы" : (replicated.SenderName ?? "Peer");
                        var previewText = replicated.IsDeleted ? "Сообщение удалено" : replicated.Text;
                        var updatedGroup = _groupRegistry.RecordMessagePreview(
                            dto.GroupId,
                            $"{senderLabel}: {previewText}",
                            replicated.TimestampUtc,
                            incrementUnread: !isMine && !isActiveChat && !replicated.IsDeleted);
                        if (updatedGroup is not null)
                        {
                            GroupUpdated?.Invoke(updatedGroup);
                        }

                        MessageReceived?.Invoke(replicated);
                    }
                    else
                    {
                        var updated = existing with
                        {
                            Text = replicated.Text,
                            EditVersion = Math.Max(existing.EditVersion, replicated.EditVersion),
                            EditedAtUtc = replicated.EditedAtUtc ?? existing.EditedAtUtc,
                            IsDeleted = existing.IsDeleted || replicated.IsDeleted,
                            DeletedAtUtc = replicated.DeletedAtUtc ?? existing.DeletedAtUtc
                        };
                        MessageUpdated?.Invoke(updated);
                        await RefreshConversationPreviewIfLatestAsync(updated, CancellationToken.None)
                            .ConfigureAwait(false);
                    }

                    if (isMine)
                    {
                        await _messageStore.RemovePendingDeliveryByMessageAsync(
                            remotePeerId,
                            entry.MessageId,
                            PendingOpKind.Send,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }

                break;
            }
        }
    }

    private void SendMutationAckBestEffort(PeerInfo peer, Guid opId, Guid messageId, long version)
    {
        if (_transport is null || _cts.IsCancellationRequested || opId == Guid.Empty)
        {
            return;
        }

        var ack = WireJson.Serialize(new MutationAckPayload
        {
            OpId = opId,
            MessageId = messageId,
            Version = version
        });

        _ = Task.Run(async () =>
        {
            try
            {
                using var ackCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                ackCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                await _transport.SendAsync(peer, PacketType.MutationAck, ack, ackCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort mutation ACK.
            }
        });
    }

    private async Task BroadcastGroupSyncAsync(GroupConversation group, PacketType packetType, CancellationToken ct)
    {
        if (_transport is null)
        {
            return;
        }

        var payload = WireJson.Serialize(ToSyncPayload(group));
        var tasks = group.MemberIds
            .Where(id => id != Profile.PeerId)
            .Select(async id =>
            {
                if (_registry.TryGet(id, out var peer) && peer is not null && peer.Status != PeerStatus.Offline)
                {
                    await _transport.SendAsync(peer, packetType, payload, ct).ConfigureAwait(false);
                }
            });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static GroupSyncPayload ToSyncPayload(GroupConversation group) => new()
    {
        GroupId = group.GroupId,
        Title = group.Title,
        Kind = group.Kind,
        Version = group.Version,
        AvatarColorHex = group.AvatarColorHex,
        MemberIds = [.. group.MemberIds],
        MemberNames = new Dictionary<Guid, string>(group.MemberNames)
    };

    private async Task ApplyRemoteAckAsync(Guid conversationId, Guid messageId, MessageDeliveryState ackState)
    {
        if (ackState is not (MessageDeliveryState.Delivered or MessageDeliveryState.Read))
        {
            return;
        }

        if (conversationId != Guid.Empty)
        {
            var existing = (await _messageStore.GetMessagesAsync(conversationId, 200, null, CancellationToken.None)
                .ConfigureAwait(false)).FirstOrDefault(m => m.MessageId == messageId);
            if (existing is not null && (int)existing.DeliveryState >= (int)ackState)
            {
                return;
            }
        }

        await UpdateMessageStateAsync(messageId, ackState, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task UpdateMessageStateAsync(Guid messageId, MessageDeliveryState newState, CancellationToken ct)
    {
        await _messageStore.UpdateDeliveryStateAsync(messageId, newState, ct).ConfigureAwait(false);
        MessageStateChanged?.Invoke(messageId, newState);
    }

    private async Task WatchdogLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;
                var expired = _registry.ExpireStalePeers(now, PeerPresenceTtl);
                foreach (var peer in expired)
                {
                    PeerUpdated?.Invoke(peer);
                    EmitLog($"Peer '{peer.DisplayName}' timed out -> Offline");
                }

                var expiredTyping = _groupRegistry.ExpireTyping(now);
                foreach (var group in expiredTyping)
                {
                    GroupUpdated?.Invoke(group);
                }

                if (_groupRegistry.ExpireDiscoveredRooms(now, PeerPresenceTtl))
                {
                    PublicRoomsChanged?.Invoke();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                EmitLog($"Watchdog tick error: {ex.Message}");
            }
        }
    }

    private void EmitLog(string message)
    {
        NetworkLog?.Invoke($"[{DateTime.Now:HH:mm:ss}] {message}");
    }

    private static IPAddress ResolveLocalIPv4Address()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("192.0.2.1", 65530);
            if (socket.LocalEndPoint is IPEndPoint ep)
            {
                return ep.Address;
            }
        }
        catch
        {
            // Ignore when offline/isolated.
        }

        return IPAddress.Loopback;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);

        if (_discovery is not null)
        {
            await _discovery.DisposeAsync().ConfigureAwait(false);
        }

        if (_transport is not null)
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }

        if (_watchdogTask is not null)
        {
            await Task.WhenAny(_watchdogTask, Task.Delay(400)).ConfigureAwait(false);
        }

        if (_messageStore is IAsyncDisposable asyncStore)
        {
            await asyncStore.DisposeAsync().ConfigureAwait(false);
        }
        else if (_messageStore is IDisposable syncStore)
        {
            syncStore.Dispose();
        }

        _cts.Dispose();
    }
}
