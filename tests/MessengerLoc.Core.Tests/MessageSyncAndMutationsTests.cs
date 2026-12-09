using System.Net;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Storage;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class MessageSyncAndMutationsTests
{
    [Fact]
    public async Task SqliteMessageStore_EditDeleteOutboxAndRank_PersistAcrossRestart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"mloc-sync-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "sync.db");

        var peerId = Guid.NewGuid();
        var msgId1 = Guid.NewGuid();
        var msgId2 = Guid.NewGuid();

        try
        {
            await using (var store = new SqliteMessageStore(dbPath))
            {
                await store.SaveMessageAsync(new ChatMessage
                {
                    MessageId = msgId1,
                    ConversationId = peerId,
                    SenderId = Guid.NewGuid(),
                    IsOutgoing = true,
                    Text = "Initial draft",
                    DeliveryState = MessageDeliveryState.Sending
                });

                await store.UpdateDeliveryStateAsync(msgId1, MessageDeliveryState.Queued);
                await store.UpdateDeliveryStateAsync(msgId1, MessageDeliveryState.Sent);
                await store.UpdateDeliveryStateAsync(msgId1, MessageDeliveryState.Read);
                // Failed must not overwrite Read
                await store.UpdateDeliveryStateAsync(msgId1, MessageDeliveryState.Failed);

                Assert.True(await store.EditMessageAsync(msgId1, "Edited draft v1", 1, DateTimeOffset.UtcNow));
                Assert.False(await store.EditMessageAsync(msgId1, "Stale edit", 1, DateTimeOffset.UtcNow));
                Assert.True(await store.EditMessageAsync(msgId1, "Edited draft v2", 2, DateTimeOffset.UtcNow));

                await store.SaveMessageAsync(new ChatMessage
                {
                    MessageId = msgId2,
                    ConversationId = peerId,
                    SenderId = Guid.NewGuid(),
                    IsOutgoing = true,
                    Text = "To be deleted",
                    DeliveryState = MessageDeliveryState.Queued
                });
                Assert.True(await store.DeleteMessageAsync(msgId2, DateTimeOffset.UtcNow, deleteVersion: 1));

                await store.EnqueuePendingDeliveryAsync(new PendingDelivery
                {
                    OpId = Guid.NewGuid(),
                    TargetPeerId = peerId,
                    ConversationId = peerId,
                    MessageId = msgId1,
                    OpKind = PendingOpKind.Edit,
                    PacketType = 0x08,
                    Payload = [1, 2],
                    Version = 1
                });
                await store.EnqueuePendingDeliveryAsync(new PendingDelivery
                {
                    OpId = Guid.NewGuid(),
                    TargetPeerId = peerId,
                    ConversationId = peerId,
                    MessageId = msgId1,
                    OpKind = PendingOpKind.Edit,
                    PacketType = 0x08,
                    Payload = [3, 4, 5],
                    Version = 2
                });
            }

            await using (var reopened = new SqliteMessageStore(dbPath))
            {
                var msgs = await reopened.GetMessagesAsync(peerId);
                Assert.Equal(2, msgs.Count);

                Assert.Equal("Edited draft v2", msgs[0].Text);
                Assert.Equal(2, msgs[0].EditVersion);
                Assert.NotNull(msgs[0].EditedAtUtc);
                Assert.Equal(MessageDeliveryState.Read, msgs[0].DeliveryState);

                Assert.True(msgs[1].IsDeleted);
                Assert.Equal(string.Empty, msgs[1].Text);
                Assert.NotNull(msgs[1].DeletedAtUtc);

                var pending = await reopened.GetPendingDeliveriesForPeerAsync(peerId);
                Assert.Single(pending);
                Assert.Equal(2, pending[0].Version);
                Assert.Equal(new byte[] { 3, 4, 5 }, pending[0].Payload);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DirectOfflineOutbox_SendEditDelete_DeliverAutomaticallyWhenPeerComesOnline()
    {
        var bobStore = new InMemoryMessageStore();
        var bobProfile = new EphemeralProfileStore("Bob");

        await using var alice = new MessengerNode(
            new LaunchOptions { TcpPort = 0, DiscoveryPort = 45888 },
            ClientKind.Tui,
            new EphemeralProfileStore("Alice"),
            new InMemoryMessageStore());

        await using var bobOffline = new MessengerNode(
            new LaunchOptions { TcpPort = 0, DiscoveryPort = 45888 },
            ClientKind.Tui,
            bobProfile,
            bobStore);

        await alice.StartAsync(enableUdpDiscovery: false);
        var bobId = (await bobProfile.LoadOrCreateAsync("default")).PeerId;

        // Alice knows Bob exists, but Bob is currently Offline.
        alice.RegisterDirectPeer(new PeerInfo
        {
            PeerId = bobId,
            DisplayName = "Bob",
            EndPoint = new IPEndPoint(IPAddress.Loopback, 1),
            Status = PeerStatus.Offline,
            ClientKind = ClientKind.Tui
        });

        var sent1 = await alice.SendMessageAsync(bobId, "Hello offline Bob");
        Assert.Equal(MessageDeliveryState.Queued, sent1.DeliveryState);

        var edited1 = await alice.EditMessageAsync(sent1.MessageId, "Hello edited Bob!");
        Assert.NotNull(edited1);
        Assert.Equal("Hello edited Bob!", edited1.Text);

        var sent2 = await alice.SendMessageAsync(bobId, "Oops mistake");
        Assert.Equal(MessageDeliveryState.Queued, sent2.DeliveryState);
        var deleted2 = await alice.DeleteMessageAsync(sent2.MessageId);
        Assert.NotNull(deleted2);
        Assert.True(deleted2.IsDeleted);

        // Now Bob comes online.
        await bobOffline.StartAsync(enableUdpDiscovery: false);
        var bothSyncedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task CheckBobReceivedAll()
        {
            var bobMsgs = await bobOffline.GetConversationMessagesAsync(alice.Profile.PeerId);
            var m1 = bobMsgs.FirstOrDefault(m => m.MessageId == sent1.MessageId);
            var m2 = bobMsgs.FirstOrDefault(m => m.MessageId == sent2.MessageId);
            if (m1 is not null && m1.Text == "Hello edited Bob!" && m1.EditVersion == 1 &&
                m2 is not null && m2.IsDeleted)
            {
                bothSyncedTcs.TrySetResult();
            }
        }

        bobOffline.MessageReceived += msg => { _ = CheckBobReceivedAll(); };
        bobOffline.MessageUpdated += msg => { _ = CheckBobReceivedAll(); };

        var deliveredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.MessageStateChanged += (id, state) =>
        {
            if (id == sent1.MessageId && state is MessageDeliveryState.Delivered or MessageDeliveryState.Read)
            {
                deliveredTcs.TrySetResult();
            }
        };

        // Alice learns Bob is back Online at Bob's listening port (e.g. via beacon or reconnect).
        bobOffline.RegisterDirectPeer(new PeerInfo
        {
            PeerId = alice.Profile.PeerId,
            DisplayName = alice.Profile.DisplayName,
            EndPoint = new IPEndPoint(IPAddress.Loopback, alice.ListeningPort),
            Status = PeerStatus.Online,
            ClientKind = ClientKind.Tui
        });
        alice.RegisterDirectPeer(new PeerInfo
        {
            PeerId = bobId,
            DisplayName = "Bob",
            EndPoint = new IPEndPoint(IPAddress.Loopback, bobOffline.ListeningPort),
            Status = PeerStatus.Online,
            ClientKind = ClientKind.Tui
        });

        await bothSyncedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await deliveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GroupPeerReplication_DeliversMissedMessagesEditsAndDeletes_EvenWhenAuthorIsOffline()
    {
        var alice = new MessengerNode(
            new LaunchOptions { TcpPort = 0, DiscoveryPort = 45888 },
            ClientKind.Tui,
            new EphemeralProfileStore("Alice"),
            new InMemoryMessageStore());

        await using var bob = new MessengerNode(
            new LaunchOptions { TcpPort = 0, DiscoveryPort = 45888 },
            ClientKind.Tui,
            new EphemeralProfileStore("Bob"),
            new InMemoryMessageStore());

        var charlieProfile = new EphemeralProfileStore("Charlie");
        await using var charlie = new MessengerNode(
            new LaunchOptions { TcpPort = 0, DiscoveryPort = 45888 },
            ClientKind.Tui,
            charlieProfile,
            new InMemoryMessageStore());

        await alice.StartAsync(enableUdpDiscovery: false);
        await bob.StartAsync(enableUdpDiscovery: false);
        var charlieId = (await charlieProfile.LoadOrCreateAsync("default")).PeerId;

        RegisterOnline(alice, bob);
        RegisterOnline(bob, alice);

        // Alice creates group with Bob (online) and Charlie (offline at first).
        alice.RegisterDirectPeer(new PeerInfo
        {
            PeerId = charlieId,
            DisplayName = "Charlie",
            EndPoint = new IPEndPoint(IPAddress.Loopback, 1),
            Status = PeerStatus.Offline,
            ClientKind = ClientKind.Tui
        });

        var bobGotGroup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.GroupUpdated += _ => bobGotGroup.TrySetResult();

        var group = await alice.CreateGroupAsync("SyncSquad", GroupKind.Private, [bob.Profile.PeerId, charlieId]);
        await bobGotGroup.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var bobGotEditAndDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid m1Id = Guid.Empty;
        Guid m2Id = Guid.Empty;

        async Task CheckBobSynced()
        {
            if (m1Id == Guid.Empty || m2Id == Guid.Empty) return;
            var msgs = await bob.GetConversationMessagesAsync(group.GroupId);
            var m1 = msgs.FirstOrDefault(m => m.MessageId == m1Id);
            var m2 = msgs.FirstOrDefault(m => m.MessageId == m2Id);
            if (m1 is not null && m1.Text == "Updated agenda" && m1.EditVersion == 1 &&
                m2 is not null && m2.IsDeleted)
            {
                bobGotEditAndDelete.TrySetResult();
            }
        }

        bob.MessageReceived += msg => { _ = CheckBobSynced(); };
        bob.MessageUpdated += msg => { _ = CheckBobSynced(); };

        var m1 = await alice.SendGroupMessageAsync(group.GroupId, "Initial agenda");
        m1Id = m1.MessageId;
        await alice.EditMessageAsync(m1.MessageId, "Updated agenda");

        var m2 = await alice.SendGroupMessageAsync(group.GroupId, "Secret note");
        m2Id = m2.MessageId;
        await alice.DeleteMessageAsync(m2.MessageId);
        await CheckBobSynced();

        await bobGotEditAndDelete.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Original author Alice shuts down completely before Charlie ever connects!
        await alice.DisposeAsync();

        // Now Charlie comes online and discovers Bob (not Alice!).
        await charlie.StartAsync(enableUdpDiscovery: false);

        var charlieReplicatedAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task CheckCharlieSynced()
        {
            var msgs = await charlie.GetConversationMessagesAsync(group.GroupId);
            var cm1 = msgs.FirstOrDefault(m => m.MessageId == m1Id);
            var cm2 = msgs.FirstOrDefault(m => m.MessageId == m2Id);
            if (cm1 is not null && cm1.Text == "Updated agenda" && cm1.EditVersion == 1 &&
                cm2 is not null && cm2.IsDeleted)
            {
                charlieReplicatedAll.TrySetResult();
            }
        }

        charlie.MessageReceived += msg => { _ = CheckCharlieSynced(); };
        charlie.MessageUpdated += msg => { _ = CheckCharlieSynced(); };

        RegisterOnline(bob, charlie);
        RegisterOnline(charlie, bob);

        await charlieReplicatedAll.Task.WaitAsync(TimeSpan.FromSeconds(6));
    }

    private static void RegisterOnline(MessengerNode owner, MessengerNode remote)
    {
        owner.RegisterDirectPeer(new PeerInfo
        {
            PeerId = remote.Profile.PeerId,
            DisplayName = remote.Profile.DisplayName,
            EndPoint = new IPEndPoint(IPAddress.Loopback, remote.ListeningPort),
            Status = PeerStatus.Online,
            ClientKind = ClientKind.Tui,
            AvatarColorHex = remote.Profile.AvatarColorHex
        });
    }

    private sealed class EphemeralProfileStore(string name) : IProfileStore
    {
        private UserProfile _profile = new()
        {
            PeerId = Guid.NewGuid(),
            DisplayName = name,
            Status = PeerStatus.Online,
            AvatarColorHex = "#89B4FA"
        };

        public Task<UserProfile> LoadOrCreateAsync(string slot, string? displayNameOverride = null, CancellationToken cancellationToken = default)
        {
            _profile = _profile with { AvatarColorHex = UserProfile.PickAvatarColor(_profile.PeerId) };
            return Task.FromResult(_profile);
        }

        public Task SaveAsync(string slot, UserProfile profile, CancellationToken cancellationToken = default)
        {
            _profile = profile;
            return Task.CompletedTask;
        }
    }
}
