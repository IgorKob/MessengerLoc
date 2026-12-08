using MessengerLoc.Core.Models;
using MessengerLoc.Core.Protocol;
using MessengerLoc.Core.Storage;
using Xunit;

namespace MessengerLoc.Core.Tests;

public sealed class LaunchOptionsTests
{
    [Fact]
    public void Parse_SupportsGlyphAndHelpFlags()
    {
        var compat = LaunchOptions.Parse(["--compat", "--profile", "alice"]);
        Assert.Equal(GlyphMode.Compat, compat.GlyphMode);
        Assert.Equal("alice", compat.ProfileSlot);
        Assert.False(compat.ShowHelp);

        var ascii = LaunchOptions.Parse(["--ascii"]);
        Assert.Equal(GlyphMode.Ascii, ascii.GlyphMode);

        var explicitRich = LaunchOptions.Parse(["--glyphs", "rich", "--help"]);
        Assert.Equal(GlyphMode.Rich, explicitRich.GlyphMode);
        Assert.True(explicitRich.ShowHelp);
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
