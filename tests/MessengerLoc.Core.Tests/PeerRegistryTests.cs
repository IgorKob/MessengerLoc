using System.Net;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Network;
using MessengerLoc.Core.Protocol;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class PeerRegistryTests
{
    [Fact]
    public void UpsertFromBeacon_PreservesUnreadAndPreview()
    {
        var registry = new PeerRegistry();
        var peerId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow;

        registry.UpsertFromBeacon(new PeerBeacon
        {
            PeerId = peerId,
            DisplayName = "Alice",
            TcpPort = 5001,
            Status = PeerStatus.Online,
            ClientKind = ClientKind.Tui
        }, IPAddress.Loopback, t0);

        registry.RecordMessagePreview(peerId, "Hey!", t0.AddSeconds(1), incrementUnread: true);

        var updated = registry.UpsertFromBeacon(new PeerBeacon
        {
            PeerId = peerId,
            DisplayName = "AliceUpdated",
            TcpPort = 5001,
            Status = PeerStatus.Away,
            StatusText = "Coffee",
            ClientKind = ClientKind.Tui
        }, IPAddress.Loopback, t0.AddSeconds(2));

        Assert.Equal("AliceUpdated", updated.DisplayName);
        Assert.Equal(PeerStatus.Away, updated.Status);
        Assert.Equal("Coffee", updated.StatusText);
        Assert.Equal(1, updated.UnreadCount);
        Assert.Equal("Hey!", updated.LastMessagePreview);
    }

    [Fact]
    public void ExpireStalePeers_TransitionsTimedOutPeersToOffline()
    {
        var registry = new PeerRegistry();
        var peerId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow;

        registry.UpsertFromBeacon(new PeerBeacon
        {
            PeerId = peerId,
            DisplayName = "Bob",
            TcpPort = 5002,
            Status = PeerStatus.Online
        }, IPAddress.Loopback, t0);

        registry.SetTyping(peerId, true);

        var expired = registry.ExpireStalePeers(t0.AddSeconds(10), TimeSpan.FromSeconds(7));
        Assert.Single(expired);
        Assert.Equal(PeerStatus.Offline, expired[0].Status);
        Assert.False(expired[0].IsTyping);
    }

    [Fact]
    public void MarkGoodbye_SetsOfflineImmediately()
    {
        var registry = new PeerRegistry();
        var peerId = Guid.NewGuid();

        registry.UpsertFromBeacon(new PeerBeacon
        {
            PeerId = peerId,
            DisplayName = "Charlie",
            TcpPort = 5003,
            Status = PeerStatus.Online
        }, IPAddress.Loopback, DateTimeOffset.UtcNow);

        var offline = registry.MarkGoodbye(peerId);
        Assert.NotNull(offline);
        Assert.Equal(PeerStatus.Offline, offline.Status);
    }
}
