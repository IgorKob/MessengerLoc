using System.Net;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Storage;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class SqliteMessageStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"MessengerLoc_SqliteTests_{Guid.NewGuid():N}");

    private string CreateDbPath()
    {
        Directory.CreateDirectory(_tempDir);
        return Path.Combine(_tempDir, $"test_{Guid.NewGuid():N}.db");
    }

    [Fact]
    public async Task SaveAndGetMessages_PersistsAcrossStoreReopen()
    {
        var dbPath = CreateDbPath();
        var peerId = Guid.NewGuid();
        var selfId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);

        await using (var store = new SqliteMessageStore(dbPath))
        {
            await store.SaveMessageAsync(new ChatMessage
            {
                MessageId = Guid.NewGuid(),
                ConversationId = peerId,
                SenderId = selfId,
                SenderName = "Alice",
                IsOutgoing = true,
                Text = "First message",
                TimestampUtc = t0,
                DeliveryState = MessageDeliveryState.Sent
            });

            await store.SaveMessageAsync(new ChatMessage
            {
                MessageId = Guid.NewGuid(),
                ConversationId = peerId,
                SenderId = peerId,
                SenderName = "Bob",
                IsOutgoing = false,
                Text = "Reply from Bob",
                TimestampUtc = t0.AddSeconds(10),
                DeliveryState = MessageDeliveryState.Delivered
            });
        }

        await using var reopened = new SqliteMessageStore(dbPath);
        var loaded = await reopened.GetMessagesAsync(peerId);

        Assert.Equal(2, loaded.Count);
        Assert.Equal("First message", loaded[0].Text);
        Assert.True(loaded[0].IsOutgoing);
        Assert.Equal(MessageDeliveryState.Sent, loaded[0].DeliveryState);

        Assert.Equal("Reply from Bob", loaded[1].Text);
        Assert.False(loaded[1].IsOutgoing);
        Assert.Equal(MessageDeliveryState.Delivered, loaded[1].DeliveryState);
    }

    [Fact]
    public async Task UpdateDeliveryState_AdvancesMonotonically()
    {
        var dbPath = CreateDbPath();
        var msgId = Guid.NewGuid();
        var peerId = Guid.NewGuid();

        await using var store = new SqliteMessageStore(dbPath);
        await store.SaveMessageAsync(new ChatMessage
        {
            MessageId = msgId,
            ConversationId = peerId,
            SenderId = Guid.NewGuid(),
            IsOutgoing = true,
            Text = "Track state",
            TimestampUtc = DateTimeOffset.UtcNow,
            DeliveryState = MessageDeliveryState.Sending
        });

        await store.UpdateDeliveryStateAsync(msgId, MessageDeliveryState.Read);
        await store.UpdateDeliveryStateAsync(msgId, MessageDeliveryState.Delivered); // Should not downgrade

        var msgs = await store.GetMessagesAsync(peerId);
        Assert.Single(msgs);
        Assert.Equal(MessageDeliveryState.Read, msgs[0].DeliveryState);
    }

    [Fact]
    public async Task GetKnownPeers_IncludesLastPreviewAndUnreadCount_UntilMarkedRead()
    {
        var dbPath = CreateDbPath();
        var peerId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);

        await using (var store = new SqliteMessageStore(dbPath))
        {
            await store.UpsertKnownPeerAsync(new PeerInfo
            {
                PeerId = peerId,
                DisplayName = "Bob",
                EndPoint = new IPEndPoint(IPAddress.Parse("192.168.1.42"), 51234),
                Status = PeerStatus.Online,
                StatusText = "Coding",
                ClientKind = ClientKind.Gui,
                AvatarColorHex = "#A6E3A1",
                LastSeenUtc = t0
            });

            await store.SaveMessageAsync(new ChatMessage
            {
                MessageId = Guid.NewGuid(),
                ConversationId = peerId,
                SenderId = peerId,
                SenderName = "Bob",
                IsOutgoing = false,
                Text = "Msg 1",
                TimestampUtc = t0.AddSeconds(5),
                DeliveryState = MessageDeliveryState.Delivered
            });

            await store.SaveMessageAsync(new ChatMessage
            {
                MessageId = Guid.NewGuid(),
                ConversationId = peerId,
                SenderId = peerId,
                SenderName = "Bob",
                IsOutgoing = false,
                Text = "Latest unread!",
                TimestampUtc = t0.AddSeconds(15),
                DeliveryState = MessageDeliveryState.Delivered
            });
        }

        await using var reopened = new SqliteMessageStore(dbPath);
        var peers = await reopened.GetKnownPeersAsync();
        Assert.Single(peers);
        Assert.Equal("Bob", peers[0].DisplayName);
        Assert.Equal(PeerStatus.Offline, peers[0].Status);
        Assert.Equal(2, peers[0].UnreadCount);
        Assert.Equal("Latest unread!", peers[0].LastMessagePreview);

        var readMsgs = await reopened.MarkConversationReadAsync(peerId);
        Assert.Equal(2, readMsgs.Count);

        var peersAfterRead = await reopened.GetKnownPeersAsync();
        Assert.Equal(0, peersAfterRead[0].UnreadCount);
    }

    [Fact]
    public async Task GetMessages_SupportsBeforeUtcAndLimitPagination()
    {
        var dbPath = CreateDbPath();
        var peerId = Guid.NewGuid();
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);

        await using var store = new SqliteMessageStore(dbPath);
        for (var i = 0; i < 5; i++)
        {
            await store.SaveMessageAsync(new ChatMessage
            {
                MessageId = Guid.NewGuid(),
                ConversationId = peerId,
                SenderId = peerId,
                IsOutgoing = false,
                Text = $"M{i}",
                TimestampUtc = baseTime.AddSeconds(i * 10),
                DeliveryState = MessageDeliveryState.Delivered
            });
        }

        var latestTwo = await store.GetMessagesAsync(peerId, limit: 2);
        Assert.Equal(["M3", "M4"], latestTwo.Select(m => m.Text).ToArray());

        var olderTwo = await store.GetMessagesAsync(peerId, limit: 2, beforeUtc: latestTwo[0].TimestampUtc);
        Assert.Equal(["M1", "M2"], olderTwo.Select(m => m.Text).ToArray());
    }

    [Fact]
    public async Task MessengerNode_RestartWithSameSqliteDb_RestoresPeersAndConversation()
    {
        var aliceDb = CreateDbPath();
        var aliceProfileDir = Path.Combine(_tempDir, "alice_profile");
        var bobProfileDir = Path.Combine(_tempDir, "bob_profile");
        var bobDb = CreateDbPath();

        var aliceOptions = new LaunchOptions { ProfileSlot = "alice", DisplayNameOverride = "Alice" };
        var bobOptions = new LaunchOptions { ProfileSlot = "bob", DisplayNameOverride = "Bob" };

        Guid bobId;
        await using (var alice = new MessengerNode(aliceOptions, ClientKind.Tui, new JsonProfileStore(aliceProfileDir), new SqliteMessageStore(aliceDb)))
        await using (var bob = new MessengerNode(bobOptions, ClientKind.Gui, new JsonProfileStore(bobProfileDir), new SqliteMessageStore(bobDb)))
        {
            await alice.StartAsync(enableUdpDiscovery: false);
            await bob.StartAsync(enableUdpDiscovery: false);
            bobId = bob.Profile.PeerId;

            alice.RegisterDirectPeer(new PeerInfo
            {
                PeerId = bob.Profile.PeerId,
                DisplayName = bob.Profile.DisplayName,
                EndPoint = new IPEndPoint(IPAddress.Loopback, bob.ListeningPort),
                Status = PeerStatus.Online,
                ClientKind = ClientKind.Gui
            });
            bob.RegisterDirectPeer(new PeerInfo
            {
                PeerId = alice.Profile.PeerId,
                DisplayName = alice.Profile.DisplayName,
                EndPoint = new IPEndPoint(IPAddress.Loopback, alice.ListeningPort),
                Status = PeerStatus.Online,
                ClientKind = ClientKind.Tui
            });

            var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            alice.MessageReceived += msg =>
            {
                if (!msg.IsOutgoing) received.TrySetResult(true);
            };

            await bob.SendMessageAsync(alice.Profile.PeerId, "Remember me after restart!");
            Assert.True(await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        // Restart Alice with the same profile & SQLite DB (Bob is offline now).
        await using var aliceRestarted = new MessengerNode(
            aliceOptions,
            ClientKind.Tui,
            new JsonProfileStore(aliceProfileDir),
            new SqliteMessageStore(aliceDb));
        await aliceRestarted.StartAsync(enableUdpDiscovery: false);

        var restoredPeers = aliceRestarted.GetPeers();
        Assert.Single(restoredPeers);
        Assert.Equal(bobId, restoredPeers[0].PeerId);
        Assert.Equal(PeerStatus.Offline, restoredPeers[0].Status);
        Assert.Equal(1, restoredPeers[0].UnreadCount);
        Assert.Equal("Remember me after restart!", restoredPeers[0].LastMessagePreview);

        var restoredMessages = await aliceRestarted.GetConversationMessagesAsync(bobId);
        Assert.Single(restoredMessages);
        Assert.Equal("Remember me after restart!", restoredMessages[0].Text);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors on locked temp files if any.
        }
    }
}
