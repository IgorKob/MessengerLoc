using MessengerLoc.Core.Models;

namespace MessengerLoc.Core.Storage;

/// <summary>
/// Persists local user identity and profile settings per launch slot.
/// </summary>
public interface IProfileStore
{
    Task<UserProfile> LoadOrCreateAsync(
        string slot,
        string? displayNameOverride = null,
        CancellationToken cancellationToken = default);

    Task SaveAsync(string slot, UserProfile profile, CancellationToken cancellationToken = default);
}
