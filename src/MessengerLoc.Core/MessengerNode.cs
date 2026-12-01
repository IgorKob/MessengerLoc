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
    private readonly CancellationTokenSource _cts = new();

    private UdpPeerDiscovery? _discovery;
    private TcpPeerTransport? _transport;
    private Task? _watchdogTask;
    private Guid? _activeConversationId;

    public UserProfile Profile { get; private set; } = new();
    public int ListeningPort => _transport?.ListeningPort ?? 0;
    public IPAddress LocalAddress { get; private set; } = IPAddress.Loopback;

    public event Action<PeerInfo>? PeerUpdated;
    public event Action<ChatMessage>? MessageReceived;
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
            _discovery.Start();
        }

        _watchdogTask = Task.Run(() => WatchdogLoopAsync(_cts.Token));
        ProfileChanged?.Invoke(Profile);
        EmitLog($"Node started as '{Profile.DisplayName}' ({Profile.PeerId.ToString("N")[..8]}) on {LocalAddress}:{ListeningPort}");
    }

    public IReadOnlyList<PeerInfo> GetPeers() => _registry.GetSnapshot();

    public PeerInfo? GetPeer(Guid peerId) => _registry.TryGet(peerId, out var peer) ? peer : null;

    public Task<IReadOnlyList<ChatMessage>> GetConversationMessagesAsync(
        Guid conversationId,
        int limit = 200,
        CancellationToken cancellationToken = default) =>
        _messageStore.GetMessagesAsync(conversationId, limit, null, cancellationToken);

    public void SetActiveConversation(Guid? peerId)
    {
        _activeConversationId = peerId;
    }

    public async Task MarkConversationReadAsync(Guid peerId, CancellationToken cancellationToken = default)
    {
        var cleared = _registry.ClearUnread(peerId);
        if (cleared is not null)
        {
            PeerUpdated?.Invoke(cleared);
        }

        var newlyRead = await _messageStore.MarkConversationReadAsync(peerId, cancellationToken).ConfigureAwait(false);
        if (newlyRead.Count == 0 || _transport is null || !_registry.TryGet(peerId, out var peer) || peer is null)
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

        if (_transport is null || !_registry.TryGet(peerId, out var peer) || peer is null)
        {
            await UpdateMessageStateAsync(message.MessageId, MessageDeliveryState.Failed, cancellationToken)
                .ConfigureAwait(false);
            return message with { DeliveryState = MessageDeliveryState.Failed };
        }

        var payload = WireJson.Serialize(new ChatMessagePayload
        {
            MessageId = message.MessageId,
            ConversationId = Profile.PeerId,
            ConversationKind = ConversationKind.Direct,
            SenderId = Profile.PeerId,
            Text = trimmed,
            TimestampUtc = message.TimestampUtc
        });

        var sent = await _transport.SendAsync(peer, PacketType.ChatMessage, payload, cancellationToken)
            .ConfigureAwait(false);
        var nextState = sent ? MessageDeliveryState.Sent : MessageDeliveryState.Failed;
        await UpdateMessageStateAsync(message.MessageId, nextState, cancellationToken).ConfigureAwait(false);

        return message with { DeliveryState = nextState };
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
            await _transport.BroadcastToConnectedAsync(PacketType.StatusUpdate, payload, cancellationToken)
                .ConfigureAwait(false);
        }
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

        PersistPeerIfChanged(prev, updated);
        PeerUpdated?.Invoke(updated);
        return updated;
    }

    private PeerBeacon BuildBeacon(BeaconKind kind) => new()
    {
        Kind = kind,
        PeerId = Profile.PeerId,
        DisplayName = Profile.DisplayName,
        TcpPort = ListeningPort,
        Status = kind == BeaconKind.Goodbye ? PeerStatus.Offline : Profile.Status,
        StatusText = Profile.StatusText,
        ClientKind = _clientKind,
        AvatarColorHex = Profile.AvatarColorHex
    };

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

        if (!existed || prev?.Status == PeerStatus.Offline)
        {
            EmitLog($"Discovered peer '{updated.DisplayName}' [{updated.ClientKind}] at {updated.EndPoint}");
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
            _ = _messageStore.UpsertKnownPeerAsync(updated);
        }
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

                if (_transport is not null && senderPeer is not null)
                {
                    var ack = WireJson.Serialize(new MessageAckPayload
                    {
                        MessageId = dto.MessageId,
                        ConversationId = Profile.PeerId,
                        DeliveryState = state
                    });
                    await _transport.SendAsync(senderPeer, PacketType.MessageAck, ack).ConfigureAwait(false);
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

                await UpdateMessageStateAsync(dto.MessageId, dto.DeliveryState, CancellationToken.None)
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
                    _ = _messageStore.UpsertKnownPeerAsync(updatedPeer);
                    PeerUpdated?.Invoke(updatedPeer);
                }

                break;
            }
        }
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
                var expired = _registry.ExpireStalePeers(DateTimeOffset.UtcNow, PeerPresenceTtl);
                foreach (var peer in expired)
                {
                    PeerUpdated?.Invoke(peer);
                    EmitLog($"Peer '{peer.DisplayName}' timed out -> Offline");
                }
            }
            catch (OperationCanceledException)
            {
                break;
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
