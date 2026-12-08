using MessengerLoc.Core.Models;

namespace MessengerLoc.Tui.Rendering;

/// <summary>
/// Character glyph palette for borders, status icons, spinners, and delivery markers.
/// Allows crisp rendering both in modern terminals (Cascadia Mono / Windows Terminal)
/// and legacy Windows console fonts without missing-glyph boxes.
/// </summary>
public sealed class GlyphSet
{
    public static GlyphSet Rich { get; } = new()
    {
        BoxTopLeft = '╭',
        BoxTopRight = '╮',
        BoxBottomLeft = '╰',
        BoxBottomRight = '╯',
        BoxHorizontal = '─',
        BoxVertical = '│',
        Ellipsis = "…",
        MiddleDot = '·',
        Diamond = '◈',
        HeavyVertical = '┃',
        Cursor = "▌",
        SendArrow = "▸",
        ScrollbarTrack = '│',
        ScrollbarThumb = '┃',
        StatusOnline = '●',
        StatusAway = '◐',
        StatusBusy = '⊘',
        StatusOffline = '○',
        DeliverySent = "✓",
        DeliveryDelivered = "✓✓",
        DeliveryRead = "✓✓",
        DeliveryFailed = "!",
        ArrowsVertical = "↑ / ↓",
        ArrowsHorizontal = "← / →",
        SpinnerFrames = ['⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧', '⠇', '⠏']
    };

    public static GlyphSet Compat { get; } = new()
    {
        BoxTopLeft = '┌',
        BoxTopRight = '┐',
        BoxBottomLeft = '└',
        BoxBottomRight = '┘',
        BoxHorizontal = '─',
        BoxVertical = '│',
        Ellipsis = "...",
        MiddleDot = '·',
        Diamond = '*',
        HeavyVertical = '│',
        Cursor = "_",
        SendArrow = ">",
        ScrollbarTrack = '│',
        ScrollbarThumb = '█',
        StatusOnline = '●',
        StatusAway = '~',
        StatusBusy = '×',
        StatusOffline = '○',
        DeliverySent = "+",
        DeliveryDelivered = "++",
        DeliveryRead = "++",
        DeliveryFailed = "!",
        ArrowsVertical = "↑ / ↓",
        ArrowsHorizontal = "← / →",
        SpinnerFrames = ['|', '/', '-', '\\']
    };

    public static GlyphSet Ascii { get; } = new()
    {
        BoxTopLeft = '+',
        BoxTopRight = '+',
        BoxBottomLeft = '+',
        BoxBottomRight = '+',
        BoxHorizontal = '-',
        BoxVertical = '|',
        Ellipsis = "...",
        MiddleDot = '.',
        Diamond = '*',
        HeavyVertical = '|',
        Cursor = "_",
        SendArrow = ">",
        ScrollbarTrack = ':',
        ScrollbarThumb = '#',
        StatusOnline = '*',
        StatusAway = '~',
        StatusBusy = 'x',
        StatusOffline = 'o',
        DeliverySent = "+",
        DeliveryDelivered = "++",
        DeliveryRead = "++",
        DeliveryFailed = "!",
        ArrowsVertical = "Up/Dn",
        ArrowsHorizontal = "<-/->",
        SpinnerFrames = ['|', '/', '-', '\\']
    };

    public required char BoxTopLeft { get; init; }
    public required char BoxTopRight { get; init; }
    public required char BoxBottomLeft { get; init; }
    public required char BoxBottomRight { get; init; }
    public required char BoxHorizontal { get; init; }
    public required char BoxVertical { get; init; }
    public required string Ellipsis { get; init; }
    public required char MiddleDot { get; init; }
    public required char Diamond { get; init; }
    public required char HeavyVertical { get; init; }
    public required string Cursor { get; init; }
    public required string SendArrow { get; init; }
    public required char ScrollbarTrack { get; init; }
    public required char ScrollbarThumb { get; init; }
    public required char StatusOnline { get; init; }
    public required char StatusAway { get; init; }
    public required char StatusBusy { get; init; }
    public required char StatusOffline { get; init; }
    public required string DeliverySent { get; init; }
    public required string DeliveryDelivered { get; init; }
    public required string DeliveryRead { get; init; }
    public required string DeliveryFailed { get; init; }
    public required string ArrowsVertical { get; init; }
    public required string ArrowsHorizontal { get; init; }
    public required char[] SpinnerFrames { get; init; }

    public static GlyphSet Resolve(GlyphMode mode) => mode switch
    {
        GlyphMode.Rich => Rich,
        GlyphMode.Compat => Compat,
        GlyphMode.Ascii => Ascii,
        _ => ConsoleNative.HasRichFontSupport() ? Rich : Compat
    };
}
