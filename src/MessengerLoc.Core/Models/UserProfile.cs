namespace MessengerLoc.Core.Models;

/// <summary>
/// Represents the local user's identity and presence configuration.
/// </summary>
public sealed record UserProfile
{
    private static readonly string[] Palette =
    [
        "#89B4FA", // Blue
        "#A6E3A1", // Green
        "#F9E2AF", // Yellow
        "#CBA6F7", // Mauve
        "#FAB387", // Peach
        "#94E2D5", // Teal
        "#F38BA8", // Red/Pink
        "#74C7EC"  // Sapphire
    ];

    public Guid PeerId { get; init; } = Guid.NewGuid();
    public string DisplayName { get; init; } = Environment.UserName;
    public PeerStatus Status { get; init; } = PeerStatus.Online;
    public string StatusText { get; init; } = string.Empty;
    public string AvatarColorHex { get; init; } = "#89B4FA";

    public static string PickAvatarColor(Guid peerId)
    {
        var bytes = peerId.ToByteArray();
        var index = Math.Abs(BitConverter.ToInt32(bytes, 0)) % Palette.Length;
        return Palette[index];
    }

    public static string GetInitials(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return "??";
        }

        var parts = displayName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));
        }

        var word = parts[0];
        return word.Length >= 2
            ? string.Concat(char.ToUpperInvariant(word[0]), char.ToUpperInvariant(word[1]))
            : char.ToUpperInvariant(word[0]).ToString();
    }
}
