namespace MessengerLoc.Core.Models;

/// <summary>
/// Shared CLI launch options for both TUI and GUI clients.
/// </summary>
public sealed record LaunchOptions
{
    public string ProfileSlot { get; init; } = "default";
    public string? DisplayNameOverride { get; init; }
    public int TcpPort { get; init; }
    public int DiscoveryPort { get; init; } = 45888;
    public GlyphMode GlyphMode { get; init; } = GlyphMode.Auto;
    public bool ShowHelp { get; init; }

    public static LaunchOptions Parse(string[] args)
    {
        var slot = "default";
        string? name = null;
        var tcpPort = 0;
        var discoveryPort = 45888;
        var glyphMode = GlyphMode.Auto;
        var showHelp = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg is "--help" or "-h" or "/?")
            {
                showHelp = true;
            }
            else if (arg is "--profile" or "-p" && i + 1 < args.Length)
            {
                slot = SanitizeSlot(args[++i]);
            }
            else if (arg is "--name" or "-n" && i + 1 < args.Length)
            {
                name = args[++i].Trim();
            }
            else if (arg is "--port" && i + 1 < args.Length && int.TryParse(args[++i], out var parsedPort) && parsedPort is >= 0 and <= 65535)
            {
                tcpPort = parsedPort;
            }
            else if (arg is "--discovery-port" && i + 1 < args.Length && int.TryParse(args[++i], out var parsedDisc) && parsedDisc is > 0 and <= 65535)
            {
                discoveryPort = parsedDisc;
            }
            else if (arg is "--compat")
            {
                glyphMode = GlyphMode.Compat;
            }
            else if (arg is "--ascii")
            {
                glyphMode = GlyphMode.Ascii;
            }
            else if (arg is "--glyphs" && i + 1 < args.Length)
            {
                glyphMode = args[++i].Trim().ToLowerInvariant() switch
                {
                    "rich" or "unicode" => GlyphMode.Rich,
                    "compat" or "basic" => GlyphMode.Compat,
                    "ascii" => GlyphMode.Ascii,
                    _ => GlyphMode.Auto
                };
            }
        }

        return new LaunchOptions
        {
            ProfileSlot = slot,
            DisplayNameOverride = string.IsNullOrWhiteSpace(name) ? null : name,
            TcpPort = tcpPort,
            DiscoveryPort = discoveryPort,
            GlyphMode = glyphMode,
            ShowHelp = showHelp
        };
    }

    private static string SanitizeSlot(string raw)
    {
        var chars = raw.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')
            .ToArray();
        return chars.Length == 0 ? "default" : new string(chars);
    }
}
