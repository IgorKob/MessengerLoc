using System.Text.Json;
using System.Text.Json.Serialization;
using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Storage;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UserProfile))]
internal sealed partial class ProfileJsonContext : JsonSerializerContext;

public sealed class JsonProfileStore : IProfileStore
{
    private readonly string _directory;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JsonProfileStore(string? baseDirectory = null)
    {
        _directory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MessengerLoc");
    }

    public async Task<UserProfile> LoadOrCreateAsync(
        string slot,
        string? displayNameOverride = null,
        CancellationToken cancellationToken = default)
    {
        var path = GetPath(slot);
        if (File.Exists(path))
        {
            try
            {
                await using var stream = File.OpenRead(path);
                var loaded = await JsonSerializer.DeserializeAsync(
                        stream,
                        ProfileJsonContext.Default.UserProfile,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (loaded is not null)
                {
                    var effectiveName = string.IsNullOrWhiteSpace(displayNameOverride)
                        ? loaded.DisplayName
                        : displayNameOverride.Trim();
                    var result = loaded with
                    {
                        DisplayName = effectiveName,
                        Status = loaded.Status == PeerStatus.Offline ? PeerStatus.Online : loaded.Status,
                        AvatarColorHex = string.IsNullOrWhiteSpace(loaded.AvatarColorHex)
                            ? UserProfile.PickAvatarColor(loaded.PeerId)
                            : loaded.AvatarColorHex
                    };

                    if (result != loaded)
                    {
                        await SaveAsync(slot, result, cancellationToken).ConfigureAwait(false);
                    }

                    return result;
                }
            }
            catch
            {
                // Fall through and recreate corrupted profile file.
            }
        }

        var peerId = Guid.NewGuid();
        var defaultName = string.IsNullOrWhiteSpace(displayNameOverride)
            ? (slot == "default" ? Environment.UserName : $"{Environment.UserName} ({slot})")
            : displayNameOverride.Trim();

        var created = new UserProfile
        {
            PeerId = peerId,
            DisplayName = defaultName,
            Status = PeerStatus.Online,
            StatusText = string.Empty,
            AvatarColorHex = UserProfile.PickAvatarColor(peerId)
        };

        await SaveAsync(slot, created, cancellationToken).ConfigureAwait(false);
        return created;
    }

    public async Task SaveAsync(string slot, UserProfile profile, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(_directory);
            var path = GetPath(slot);
            var tmpPath = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await using (var stream = File.Create(tmpPath))
                {
                    await JsonSerializer.SerializeAsync(
                            stream,
                            profile,
                            ProfileJsonContext.Default.UserProfile,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                File.Move(tmpPath, path, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath)) File.Delete(tmpPath);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }

                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private string GetPath(string slot) => Path.Combine(_directory, $"profile_{slot}.json");
}
