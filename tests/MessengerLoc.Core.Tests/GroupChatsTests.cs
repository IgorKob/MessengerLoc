using System.Net;
using System.Net.Sockets;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Storage;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class GroupChatsTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"MessengerLoc_GroupTests_{Guid.NewGuid():N}");

    [Fact]
    public async Task ThreeNodes_PrivateGroup_InviteMessageAndReadReceipt_Work()
    {
        await using var alice = CreateTestNode("Alice", ClientKind.Tui);
        await using var bob = CreateTestNode("Bob", ClientKind.Gui);
        await using var charlie = CreateTestNode("Charlie", ClientKind.Tui);

        await alice.StartAsync(enableUdpDiscovery: false);
        await bob.StartAsync(enableUdpDiscovery: false);
        await charlie.StartAsync(enableUdpDiscovery: false);

        RegisterAllMutual(alice, bob, charlie);

        var bobInvited = new TaskCompletionSource<GroupConversation>(TaskCreationOptions.RunContinuationsAsynchronously);
        var charlieInvited = new TaskCompletionSource<GroupConversation>(TaskCreationOptions.RunContinuationsAsynchronously);

        bob.GroupUpdated += g => bobInvited.TrySetResult(g);
        charlie.GroupUpdated += g => charlieInvited.TrySetResult(g);

        var group = await alice.CreateGroupAsync("Study Team", GroupKind.Private, [bob.Profile.PeerId, charlie.Profile.PeerId]);

        var bobGroup = await bobInvited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var charlieGroup = await charlieInvited.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Study Team", bobGroup.Title);
        Assert.Equal(3, bobGroup.MemberIds.Count);
        Assert.Equal("Study Team", charlieGroup.Title);

        var bobMsgTcs = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var charlieMsgTcs = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aliceReadTcs = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);

        bob.MessageReceived += m => { if (!m.IsOutgoing && m.ConversationId == group.GroupId) bobMsgTcs.TrySetResult(m); };
        charlie.MessageReceived += m => { if (!m.IsOutgoing && m.ConversationId == group.GroupId) charlieMsgTcs.TrySetResult(m); };
        alice.MessageStateChanged += (id, state) =>
        {
            if (state == MessageDeliveryState.Read) aliceReadTcs.TrySetResult(id);
        };

        var sent = await alice.SendGroupMessageAsync(group.GroupId, "Всем привет в группе!");

        var bobMsg = await bobMsgTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var charlieMsg = await charlieMsgTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ConversationKind.Group, bobMsg.ConversationKind);
        Assert.Equal("Alice", bobMsg.SenderName);
        Assert.Equal("Всем привет в группе!", bobMsg.Text);
        Assert.Equal("Всем привет в группе!", charlieMsg.Text);

        await bob.MarkConversationReadAsync(group.GroupId);
        Assert.Equal(sent.MessageId, await aliceReadTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task TwoNodes_PublicRoom_DiscoveryAndJoinViaUdp_Work()
    {
        var port = GetFreeUdpPort();
        await using var alice = CreateTestNode("AliceRoom", ClientKind.Tui, discoveryPort: port);
        await using var bob = CreateTestNode("BobRoom", ClientKind.Gui, discoveryPort: port);

        var bobSawRoom = new TaskCompletionSource<GroupConversation>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.PublicRoomsChanged += () =>
        {
            var rooms = bob.GetAvailablePublicRooms();
            if (rooms.Count > 0)
            {
                bobSawRoom.TrySetResult(rooms[0]);
            }
        };

        await alice.StartAsync(enableUdpDiscovery: true);
        await bob.StartAsync(enableUdpDiscovery: true);

        var createdRoom = await alice.CreateGroupAsync("#general", GroupKind.PublicRoom, []);
        var discovered = await bobSawRoom.Task.WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(createdRoom.GroupId, discovered.GroupId);
        Assert.Equal("#general", discovered.Title);

        var joined = await bob.JoinPublicRoomAsync(discovered.GroupId);
        Assert.NotNull(joined);
        Assert.Contains(bob.Profile.PeerId, joined.MemberIds);

        var aliceGotBobMsg = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        alice.MessageReceived += msg =>
        {
            if (!msg.IsOutgoing && msg.ConversationId == createdRoom.GroupId)
            {
                aliceGotBobMsg.TrySetResult(msg);
            }
        };

        await bob.SendGroupMessageAsync(createdRoom.GroupId, "Здарова в #general!");
        var received = await aliceGotBobMsg.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Здарова в #general!", received.Text);
        Assert.Equal("BobRoom", received.SenderName);
    }

    [Fact]
    public async Task GroupTyping_UpdatesTypingMembers()
    {
        await using var alice = CreateTestNode("Alice", ClientKind.Tui);
        await using var bob = CreateTestNode("Bob", ClientKind.Gui);

        await alice.StartAsync(enableUdpDiscovery: false);
        await bob.StartAsync(enableUdpDiscovery: false);
        RegisterAllMutual(alice, bob);

        var bobInvited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.GroupUpdated += g =>
        {
            if (g.Title == "TypingRoom") bobInvited.TrySetResult(true);
        };

        var group = await alice.CreateGroupAsync("TypingRoom", GroupKind.Private, [bob.Profile.PeerId]);
        Assert.True(await bobInvited.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var bobSawTyping = new TaskCompletionSource<GroupConversation>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.GroupUpdated += g =>
        {
            if (g.GroupId == group.GroupId && g.TypingMembers.Count > 0)
            {
                bobSawTyping.TrySetResult(g);
            }
        };

        await alice.SendGroupTypingAsync(group.GroupId, true);
        var updated = await bobSawTyping.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains("Alice", updated.TypingMembers);
    }

    [Fact]
    public async Task GroupHistory_PersistsInSqliteAcrossRestart()
    {
        Directory.CreateDirectory(_tempDir);
        var aliceDb = Path.Combine(_tempDir, "alice.db");
        var aliceProfileDir = Path.Combine(_tempDir, "alice_prof");
        var bobDb = Path.Combine(_tempDir, "bob.db");
        var bobProfileDir = Path.Combine(_tempDir, "bob_prof");

        var aliceOpts = new LaunchOptions { ProfileSlot = "alice", DisplayNameOverride = "Alice" };
        var bobOpts = new LaunchOptions { ProfileSlot = "bob", DisplayNameOverride = "Bob" };

        Guid groupId;
        await using (var alice = new MessengerNode(aliceOpts, ClientKind.Tui, new JsonProfileStore(aliceProfileDir), new SqliteMessageStore(aliceDb)))
        await using (var bob = new MessengerNode(bobOpts, ClientKind.Gui, new JsonProfileStore(bobProfileDir), new SqliteMessageStore(bobDb)))
        {
            await alice.StartAsync(enableUdpDiscovery: false);
            await bob.StartAsync(enableUdpDiscovery: false);
            RegisterAllMutual(alice, bob);

            var bobInvited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bobMsg = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bob.GroupUpdated += _ => bobInvited.TrySetResult(true);
            bob.MessageReceived += m => { if (!m.IsOutgoing) bobMsg.TrySetResult(true); };

            var group = await alice.CreateGroupAsync("Persistent Group", GroupKind.Private, [bob.Profile.PeerId]);
            groupId = group.GroupId;
            Assert.True(await bobInvited.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            await alice.SendGroupMessageAsync(groupId, "Saved group message!");
            Assert.True(await bobMsg.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        await using var bobRestarted = new MessengerNode(bobOpts, ClientKind.Gui, new JsonProfileStore(bobProfileDir), new SqliteMessageStore(bobDb));
        await bobRestarted.StartAsync(enableUdpDiscovery: false);

        var restoredGroups = bobRestarted.GetGroups();
        Assert.Single(restoredGroups);
        Assert.Equal("Persistent Group", restoredGroups[0].Title);
        Assert.Equal(1, restoredGroups[0].UnreadCount);
        Assert.Equal("Alice: Saved group message!", restoredGroups[0].LastMessagePreview);

        var msgs = await bobRestarted.GetConversationMessagesAsync(groupId);
        Assert.Single(msgs);
        Assert.Equal("Saved group message!", msgs[0].Text);
        Assert.Equal("Alice", msgs[0].SenderName);
    }

    private static MessengerNode CreateTestNode(string name, ClientKind kind, int discoveryPort = 45888)
    {
        var options = new LaunchOptions
        {
            ProfileSlot = $"gtest_{Guid.NewGuid():N}",
            DisplayNameOverride = name,
            TcpPort = 0,
            DiscoveryPort = discoveryPort
        };

        return new MessengerNode(options, kind, new EphemeralProfileStore(name), new InMemoryMessageStore());
    }

    private static void RegisterAllMutual(params MessengerNode[] nodes)
    {
        for (var i = 0; i < nodes.Length; i++)
        {
            for (var j = 0; j < nodes.Length; j++)
            {
                if (i == j) continue;
                nodes[i].RegisterDirectPeer(new PeerInfo
                {
                    PeerId = nodes[j].Profile.PeerId,
                    DisplayName = nodes[j].Profile.DisplayName,
                    EndPoint = new IPEndPoint(IPAddress.Loopback, nodes[j].ListeningPort),
                    Status = PeerStatus.Online,
                    ClientKind = ClientKind.Gui,
                    AvatarColorHex = nodes[j].Profile.AvatarColorHex
                });
            }
        }
    }

    private static int GetFreeUdpPort()
    {
        using var udp = new UdpClient(0);
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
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
        }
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
