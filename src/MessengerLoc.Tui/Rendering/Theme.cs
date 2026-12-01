namespace MessengerLoc.Tui.Rendering;

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static RgbColor FromHex(string? hex, RgbColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return fallback;
        }

        var span = hex.AsSpan().Trim();
        if (span.StartsWith('#'))
        {
            span = span[1..];
        }

        if (span.Length == 6 &&
            byte.TryParse(span[0..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(span[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(span[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return new RgbColor(r, g, b);
        }

        return fallback;
    }
}

public static class Theme
{
    public static readonly RgbColor BgBase = new(24, 24, 37);           // #181825
    public static readonly RgbColor BgPanel = new(30, 30, 46);          // #1E1E2E
    public static readonly RgbColor BgSurface = new(49, 50, 68);        // #313244
    public static readonly RgbColor BgSelected = new(56, 62, 92);       // #383E5C
    public static readonly RgbColor BgHeader = new(17, 17, 27);         // #11111B
    public static readonly RgbColor BgIncomingBubble = new(43, 45, 66); // #2B2D42
    public static readonly RgbColor BgOutgoingBubble = new(32, 58, 92); // #203A5C
    public static readonly RgbColor BgToast = new(36, 40, 59);          // #24283B

    public static readonly RgbColor BorderIdle = new(69, 71, 90);       // #45475A
    public static readonly RgbColor BorderFocus = new(137, 180, 250);   // #89B4FA
    public static readonly RgbColor BorderIncoming = new(74, 78, 105);  // #4A4E69
    public static readonly RgbColor BorderOutgoing = new(78, 129, 189); // #4E81BD

    public static readonly RgbColor TextPrimary = new(205, 214, 244);   // #CDD6F4
    public static readonly RgbColor TextSecondary = new(166, 173, 200); // #A6ADC8
    public static readonly RgbColor TextMuted = new(127, 132, 156);     // #7F849C
    public static readonly RgbColor TextDim = new(88, 91, 112);         // #585B70
    public static readonly RgbColor TextDark = new(24, 24, 37);         // #181825

    public static readonly RgbColor Accent = new(137, 180, 250);        // #89B4FA
    public static readonly RgbColor Mauve = new(203, 166, 247);         // #CBA6F7
    public static readonly RgbColor Teal = new(148, 226, 213);          // #94E2D5

    public static readonly RgbColor Online = new(166, 227, 161);        // #A6E3A1
    public static readonly RgbColor Away = new(249, 226, 175);          // #F9E2AF
    public static readonly RgbColor Busy = new(243, 139, 168);          // #F38BA8
    public static readonly RgbColor Offline = new(108, 112, 134);       // #6C7086
}
