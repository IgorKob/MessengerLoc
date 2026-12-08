using MessengerLoc.Core.Models;
using MessengerLoc.Core.Protocol;
using MessengerLoc.Core.Storage;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class LaunchOptionsTests
{
    [Fact]
    public void Parse_SupportsCliAndHelpFlags()
    {
        var parsed = LaunchOptions.Parse(["--profile", "alice", "--name", "Alice", "--port", "5001", "--discovery-port", "45999", "--help"]);
        Assert.Equal("alice", parsed.ProfileSlot);
        Assert.Equal("Alice", parsed.DisplayNameOverride);
        Assert.Equal(5001, parsed.TcpPort);
        Assert.Equal(45999, parsed.DiscoveryPort);
        Assert.True(parsed.ShowHelp);

        var defaults = LaunchOptions.Parse([]);
        Assert.Equal("default", defaults.ProfileSlot);
        Assert.False(defaults.ShowHelp);
    }

    [Fact]
    public async Task AotJsonContexts_RoundTripWireAndProfileModels()
    {
        var wire = new GroupSyncPayload
        {
            GroupId = Guid.NewGuid(),
            Title = "LAN Room",
            Kind = GroupKind.PublicRoom,
            Version = 3,
            MemberIds = [Guid.NewGuid()],
            MemberNames = new Dictionary<Guid, string>()
        };

        var bytes = WireJson.Serialize(wire);
        var decoded = WireJson.Deserialize<GroupSyncPayload>(bytes);
        Assert.NotNull(decoded);
        Assert.Equal(wire.GroupId, decoded.GroupId);
        Assert.Equal("LAN Room", decoded.Title);
        Assert.Equal(GroupKind.PublicRoom, decoded.Kind);

        var tempDir = Path.Combine(Path.GetTempPath(), $"mloc-prof-{Guid.NewGuid():N}");
        try
        {
            var store = new JsonProfileStore(tempDir);
            var created = await store.LoadOrCreateAsync("aot_test", "Тест AOT");
            Assert.Equal("Тест AOT", created.DisplayName);

            var reloaded = await store.LoadOrCreateAsync("aot_test");
            Assert.Equal(created.PeerId, reloaded.PeerId);
            Assert.Equal("Тест AOT", reloaded.DisplayName);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
