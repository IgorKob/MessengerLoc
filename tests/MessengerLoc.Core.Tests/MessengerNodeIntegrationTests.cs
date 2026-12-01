using System.Net;
using System.Net.Sockets;
using MessengerLoc.Core.Models;
using MessengerLoc.Core.Storage;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class MessengerNodeIntegrationTests
{
    [Fact]
    public async Task TwoNodes_DirectMessaging_And_ReadReceipts_WorkEndToEnd()
    {
        await using var alice = CreateTestNode("Alice", ClientKind.Tui);
        await using var bob = CreateTestNode("Bob", ClientKind.Gui);

        await alice.StartAsync(enableUdpDiscovery: false);
        await bob.StartAsync(enableUdpDiscovery: false);

        RegisterMutual(alice, bob);

        var bobReceived = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aliceDelivered = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var aliceRead = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);

        bob.MessageReceived += msg =>
        {
            if (!msg.IsOutgoing)
            {
                bobReceived.TrySetResult(msg);
            }
        };

        alice.MessageStateChanged += (msgId, state) =>
        {
            if (state == MessageDeliveryState.Delivered) aliceDelivered.TrySetResult(msgId);
            if (state == MessageDeliveryState.Read) aliceRead.TrySetResult(msgId);
        };

        var sent = await alice.SendMessageAsync(bob.Profile.PeerId, "Hello from Alice!");

        var incoming = await bobReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Hello from Alice!", incoming.Text);
        Assert.Equal(alice.Profile.PeerId, incoming.SenderId);
        Assert.Equal(sent.MessageId, await aliceDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Bob opens the conversation and marks it read -> Alice gets Read receipt.
        await bob.MarkConversationReadAsync(alice.Profile.PeerId);
        Assert.Equal(sent.MessageId, await aliceRead.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task TwoNodes_TypingAndProfileStatusUpdates_Propagate()
    {
        await using var alice = CreateTestNode("Alice", ClientKind.Tui);
        await using var bob = CreateTestNode("Bob", ClientKind.Gui);

        await alice.StartAsync(enableUdpDiscovery: false);
        await bob.StartAsync(enableUdpDiscovery: false);
        RegisterMutual(alice, bob);

        // Establish connection first with a message or typing ping.
        var typingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.TypingChanged += (peerId, isTyping) =>
        {
            if (peerId == alice.Profile.PeerId && isTyping)
            {
                typingTcs.TrySetResult(true);
            }
        };

        await alice.SendTypingAsync(bob.Profile.PeerId, true);
        Assert.True(await typingTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var statusTcs = new TaskCompletionSource<PeerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        bob.PeerUpdated += peer =>
        {
            if (peer.PeerId == alice.Profile.PeerId && peer.Status == PeerStatus.Busy)
            {
                statusTcs.TrySetResult(peer);
            }
        };

        await alice.UpdateProfileAsync("Alice Pro", PeerStatus.Busy, "In a meeting");
        var updated = await statusTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Alice Pro", updated.DisplayName);
        Assert.Equal(PeerStatus.Busy, updated.Status);
        Assert.Equal("In a meeting", updated.StatusText);
    }

    [Fact]
    public async Task TwoNodes_SimultaneousMessages_BothDeliverReliably()
    {
        await using var alice = CreateTestNode("Alice", ClientKind.Tui);
        await using var bob = CreateTestNode("Bob", ClientKind.Gui);

        await alice.StartAsync(enableUdpDiscovery: false);
        await bob.StartAsync(enableUdpDiscovery: false);
        RegisterMutual(alice, bob);

        var aliceGotBob = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bobGotAlice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        alice.MessageReceived += msg => { if (!msg.IsOutgoing) aliceGotBob.TrySetResult(msg.Text); };
        bob.MessageReceived += msg => { if (!msg.IsOutgoing) bobGotAlice.TrySetResult(msg.Text); };

        await Task.WhenAll(
            alice.SendMessageAsync(bob.Profile.PeerId, "Ping from Alice"),
            bob.SendMessageAsync(alice.Profile.PeerId, "Pong from Bob"));

        Assert.Equal("Pong from Bob", await aliceGotBob.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("Ping from Alice", await bobGotAlice.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task TwoNodes_UdpDiscovery_FindsEachOtherOnLoopback()
    {
        var port = GetFreeUdpPort();
        await using var alice = CreateTestNode("AliceUDP", ClientKind.Tui, discoveryPort: port);
        await using var bob = CreateTestNode("BobUDP", ClientKind.Gui, discoveryPort: port);

        var aliceFoundBob = new TaskCompletionSource<PeerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bobFoundAlice = new TaskCompletionSource<PeerInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        alice.PeerUpdated += peer =>
        {
            if (peer.DisplayName == "BobUDP" && peer.Status == PeerStatus.Online)
            {
                aliceFoundBob.TrySetResult(peer);
            }
        };

        bob.PeerUpdated += peer =>
        {
            if (peer.DisplayName == "AliceUDP" && peer.Status == PeerStatus.Online)
            {
                bobFoundAlice.TrySetResult(peer);
            }
        };

        await alice.StartAsync(enableUdpDiscovery: true);
        await bob.StartAsync(enableUdpDiscovery: true);

        var discoveredBob = await aliceFoundBob.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var discoveredAlice = await bobFoundAlice.Task.WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(ClientKind.Gui, discoveredBob.ClientKind);
        Assert.Equal(ClientKind.Tui, discoveredAlice.ClientKind);
    }

    private static MessengerNode CreateTestNode(string name, ClientKind kind, int discoveryPort = 45888)
    {
        var options = new LaunchOptions
        {
            ProfileSlot = $"test_{Guid.NewGuid():N}",
            DisplayNameOverride = name,
            TcpPort = 0,
            DiscoveryPort = discoveryPort
        };

        return new MessengerNode(options, kind, new EphemeralProfileStore(name), new InMemoryMessageStore());
    }

    private static void RegisterMutual(MessengerNode a, MessengerNode b)
    {
        a.RegisterDirectPeer(new PeerInfo
        {
            PeerId = b.Profile.PeerId,
            DisplayName = b.Profile.DisplayName,
            EndPoint = new IPEndPoint(IPAddress.Loopback, b.ListeningPort),
            Status = PeerStatus.Online,
            ClientKind = ClientKind.Gui,
            AvatarColorHex = b.Profile.AvatarColorHex
        });

        b.RegisterDirectPeer(new PeerInfo
        {
            PeerId = a.Profile.PeerId,
            DisplayName = a.Profile.DisplayName,
            EndPoint = new IPEndPoint(IPAddress.Loopback, a.ListeningPort),
            Status = PeerStatus.Online,
            ClientKind = ClientKind.Tui,
            AvatarColorHex = a.Profile.AvatarColorHex
        });
    }

    private static int GetFreeUdpPort()
    {
        using var udp = new UdpClient(0);
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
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
