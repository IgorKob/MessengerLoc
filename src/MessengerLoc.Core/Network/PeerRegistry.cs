using System.Collections.Concurrent;
using System.Net;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Protocol;

namespace MessengerLoc.Core.Network;

/// <summary>
/// Thread-safe registry of discovered/known peers and their live presence state.
/// </summary>
public sealed class PeerRegistry
{
    private readonly ConcurrentDictionary<Guid, PeerInfo> _peers = new();

    public void SeedKnownPeers(IEnumerable<PeerInfo> knownPeers)
    {
        foreach (var peer in knownPeers)
        {
            _peers.TryAdd(peer.PeerId, peer with { Status = PeerStatus.Offline, IsTyping = false });
        }
    }

    public PeerInfo UpsertFromBeacon(PeerBeacon beacon, IPAddress sourceIp, DateTimeOffset nowUtc)
    {
        var port = Math.Clamp(beacon.TcpPort, 0, 65535);
        var endPoint = new IPEndPoint(sourceIp, port);
        return _peers.AddOrUpdate(
            beacon.PeerId,
            _ => new PeerInfo
            {
                PeerId = beacon.PeerId,
                DisplayName = NormalizeName(beacon.DisplayName, beacon.PeerId),
                EndPoint = endPoint,
                Status = beacon.Status == PeerStatus.Offline ? PeerStatus.Online : beacon.Status,
                StatusText = beacon.StatusText,
                ClientKind = beacon.ClientKind,
                AvatarColorHex = string.IsNullOrWhiteSpace(beacon.AvatarColorHex)
                    ? UserProfile.PickAvatarColor(beacon.PeerId)
                    : beacon.AvatarColorHex,
                LastSeenUtc = nowUtc
            },
            (_, existing) => existing with
            {
                DisplayName = NormalizeName(beacon.DisplayName, beacon.PeerId),
                EndPoint = endPoint,
                Status = beacon.Status == PeerStatus.Offline ? PeerStatus.Online : beacon.Status,
                StatusText = beacon.StatusText,
                ClientKind = beacon.ClientKind != ClientKind.Unknown ? beacon.ClientKind : existing.ClientKind,
                AvatarColorHex = string.IsNullOrWhiteSpace(beacon.AvatarColorHex)
                    ? existing.AvatarColorHex
                    : beacon.AvatarColorHex,
                LastSeenUtc = nowUtc
            });
    }

    public PeerInfo UpsertFromHandshake(HandshakePayload handshake, IPAddress sourceIp, DateTimeOffset nowUtc)
    {
        var port = handshake.ListeningPort is > 0 and <= 65535 ? handshake.ListeningPort : 0;
        return _peers.AddOrUpdate(
            handshake.PeerId,
            _ => new PeerInfo
            {
                PeerId = handshake.PeerId,
                DisplayName = NormalizeName(handshake.DisplayName, handshake.PeerId),
                EndPoint = new IPEndPoint(sourceIp, port),
                Status = handshake.Status == PeerStatus.Offline ? PeerStatus.Online : handshake.Status,
                StatusText = handshake.StatusText,
                ClientKind = handshake.ClientKind,
                AvatarColorHex = string.IsNullOrWhiteSpace(handshake.AvatarColorHex)
                    ? UserProfile.PickAvatarColor(handshake.PeerId)
                    : handshake.AvatarColorHex,
                LastSeenUtc = nowUtc
            },
            (_, existing) => existing with
            {
                DisplayName = NormalizeName(handshake.DisplayName, handshake.PeerId),
                EndPoint = port > 0 ? new IPEndPoint(sourceIp, port) : existing.EndPoint,
                Status = handshake.Status == PeerStatus.Offline ? PeerStatus.Online : handshake.Status,
                StatusText = handshake.StatusText,
                ClientKind = handshake.ClientKind != ClientKind.Unknown ? handshake.ClientKind : existing.ClientKind,
                LastSeenUtc = nowUtc
            });
    }

    public PeerInfo? MarkGoodbye(Guid peerId)
    {
        while (_peers.TryGetValue(peerId, out var existing))
        {
            if (existing.Status == PeerStatus.Offline && !existing.IsTyping)
            {
                return existing;
            }

            var updated = existing with { Status = PeerStatus.Offline, IsTyping = false };
            if (_peers.TryUpdate(peerId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public PeerInfo? UpdateStatus(Guid peerId, StatusPayload payload, DateTimeOffset nowUtc)
    {
        while (_peers.TryGetValue(peerId, out var existing))
        {
            var updated = existing with
            {
                DisplayName = NormalizeName(payload.DisplayName, peerId),
                Status = payload.Status,
                StatusText = payload.StatusText,
                LastSeenUtc = nowUtc
            };
            if (_peers.TryUpdate(peerId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public PeerInfo? SetTyping(Guid peerId, bool isTyping)
    {
        while (_peers.TryGetValue(peerId, out var existing))
        {
            if (existing.IsTyping == isTyping)
            {
                return null;
            }

            var updated = existing with { IsTyping = isTyping };
            if (_peers.TryUpdate(peerId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public PeerInfo? RecordMessagePreview(
        Guid peerId,
        string preview,
        DateTimeOffset timestampUtc,
        bool incrementUnread)
    {
        while (_peers.TryGetValue(peerId, out var existing))
        {
            var updated = existing with
            {
                LastMessagePreview = preview,
                LastMessageAtUtc = timestampUtc,
                UnreadCount = incrementUnread ? existing.UnreadCount + 1 : existing.UnreadCount,
                IsTyping = incrementUnread ? false : existing.IsTyping
            };
            if (_peers.TryUpdate(peerId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public PeerInfo? ClearUnread(Guid peerId)
    {
        while (_peers.TryGetValue(peerId, out var existing))
        {
            if (existing.UnreadCount == 0)
            {
                return existing;
            }

            var updated = existing with { UnreadCount = 0 };
            if (_peers.TryUpdate(peerId, updated, existing))
            {
                return updated;
            }
        }

        return null;
    }

    public IReadOnlyList<PeerInfo> ExpireStalePeers(DateTimeOffset nowUtc, TimeSpan ttl)
    {
        var expired = new List<PeerInfo>();
        foreach (var (peerId, existing) in _peers)
        {
            if (existing.Status == PeerStatus.Offline)
            {
                continue;
            }

            if (nowUtc - existing.LastSeenUtc > ttl)
            {
                var updated = existing with { Status = PeerStatus.Offline, IsTyping = false };
                if (_peers.TryUpdate(peerId, updated, existing))
                {
                    expired.Add(updated);
                }
            }
        }

        return expired;
    }

    public bool TryGet(Guid peerId, out PeerInfo? peer) => _peers.TryGetValue(peerId, out peer);

    public IReadOnlyList<PeerInfo> GetSnapshot() =>
        _peers.Values
            .OrderBy(p => p.Status == PeerStatus.Offline ? 1 : 0)
            .ThenByDescending(p => p.LastMessageAtUtc ?? DateTimeOffset.MinValue)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static string NormalizeName(string? name, Guid peerId) =>
        string.IsNullOrWhiteSpace(name) ? $"Peer-{peerId.ToString("N")[..6]}" : name.Trim();
}
