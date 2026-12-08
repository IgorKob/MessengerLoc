namespace MessengerLoc.Tui.Rendering;

public static class DrawingPrimitives
{
    public static GlyphSet Glyphs { get; set; } = GlyphSet.Rich;

    public static void FillRect(CellBuffer buf, int x, int y, int width, int height, RgbColor bg)
    {
        for (var dy = 0; dy < height; dy++)
        {
            for (var dx = 0; dx < width; dx++)
            {
                buf.SetCell(x + dx, y + dy, ' ', Theme.TextPrimary, bg);
            }
        }
    }

    public static void DimRect(CellBuffer buf, int x, int y, int width, int height)
    {
        for (var dy = 0; dy < height; dy++)
        {
            for (var dx = 0; dx < width; dx++)
            {
                var c = buf.GetCell(x + dx, y + dy);
                var dimmedFg = new RgbColor((byte)(c.Fg.R / 3), (byte)(c.Fg.G / 3), (byte)(c.Fg.B / 3));
                var dimmedBg = new RgbColor((byte)(c.Bg.R / 2), (byte)(c.Bg.G / 2), (byte)(c.Bg.B / 2));
                buf.SetCell(x + dx, y + dy, c.Glyph, dimmedFg, dimmedBg, CellStyle.Dim);
            }
        }
    }

    public static void DrawRoundedBox(
        CellBuffer buf,
        int x,
        int y,
        int width,
        int height,
        RgbColor borderColor,
        RgbColor fillBg,
        string? title = null,
        RgbColor? titleColor = null)
    {
        if (width < 2 || height < 2)
        {
            return;
        }

        FillRect(buf, x, y, width, height, fillBg);

        buf.SetCell(x, y, Glyphs.BoxTopLeft, borderColor, fillBg);
        buf.SetCell(x + width - 1, y, Glyphs.BoxTopRight, borderColor, fillBg);
        buf.SetCell(x, y + height - 1, Glyphs.BoxBottomLeft, borderColor, fillBg);
        buf.SetCell(x + width - 1, y + height - 1, Glyphs.BoxBottomRight, borderColor, fillBg);

        for (var dx = 1; dx < width - 1; dx++)
        {
            buf.SetCell(x + dx, y, Glyphs.BoxHorizontal, borderColor, fillBg);
            buf.SetCell(x + dx, y + height - 1, Glyphs.BoxHorizontal, borderColor, fillBg);
        }

        for (var dy = 1; dy < height - 1; dy++)
        {
            buf.SetCell(x, y + dy, Glyphs.BoxVertical, borderColor, fillBg);
            buf.SetCell(x + width - 1, y + dy, Glyphs.BoxVertical, borderColor, fillBg);
        }

        if (!string.IsNullOrEmpty(title) && width > 6)
        {
            var label = $" {title} ";
            var maxTitleLen = width - 4;
            if (label.Length > maxTitleLen)
            {
                var ellipsis = Glyphs.Ellipsis;
                var keep = Math.Max(0, maxTitleLen - ellipsis.Length);
                label = keep > 0 ? label[..keep] + ellipsis : ellipsis[..maxTitleLen];
            }

            DrawText(buf, x + 2, y, label, titleColor ?? borderColor, fillBg, maxTitleLen, CellStyle.Bold);
        }
    }

    public static void DrawText(
        CellBuffer buf,
        int x,
        int y,
        string text,
        RgbColor fg,
        RgbColor bg,
        int maxWidth = int.MaxValue,
        CellStyle style = CellStyle.None)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0)
        {
            return;
        }

        var count = Math.Min(text.Length, maxWidth);
        if (text.Length > maxWidth && maxWidth >= 2)
        {
            var ellipsis = Glyphs.Ellipsis;
            var prefixLen = Math.Max(0, maxWidth - ellipsis.Length);
            for (var i = 0; i < prefixLen; i++)
            {
                buf.SetCell(x + i, y, text[i], fg, bg, style);
            }

            for (var j = 0; j < Math.Min(ellipsis.Length, maxWidth - prefixLen); j++)
            {
                buf.SetCell(x + prefixLen + j, y, ellipsis[j], fg, bg, style);
            }

            return;
        }

        for (var i = 0; i < count; i++)
        {
            buf.SetCell(x + i, y, text[i], fg, bg, style);
        }
    }

    public static void DrawBadge(
        CellBuffer buf,
        int x,
        int y,
        string text,
        RgbColor fg,
        RgbColor bg,
        CellStyle style = CellStyle.Bold)
    {
        DrawText(buf, x, y, $" {text} ", fg, bg, text.Length + 2, style);
    }

    public static List<string> WrapText(string text, int maxWidth)
    {
        var lines = new List<string>();
        if (maxWidth <= 1)
        {
            lines.Add(text);
            return lines;
        }

        var rawParagraphs = text.Replace("\r\n", "\n").Split('\n');
        foreach (var paragraph in rawParagraphs)
        {
            if (paragraph.Length == 0)
            {
                lines.Add(string.Empty);
                continue;
            }

            var current = string.Empty;
            var words = paragraph.Split(' ');
            foreach (var word in words)
            {
                if (word.Length > maxWidth)
                {
                    if (current.Length > 0)
                    {
                        lines.Add(current);
                        current = string.Empty;
                    }

                    var offset = 0;
                    while (offset < word.Length)
                    {
                        var take = Math.Min(maxWidth, word.Length - offset);
                        lines.Add(word.Substring(offset, take));
                        offset += take;
                    }

                    continue;
                }

                if (current.Length == 0)
                {
                    current = word;
                }
                else if (current.Length + 1 + word.Length <= maxWidth)
                {
                    current = $"{current} {word}";
                }
                else
                {
                    lines.Add(current);
                    current = word;
                }
            }

            if (current.Length > 0)
            {
                lines.Add(current);
            }
        }

        if (lines.Count == 0)
        {
            lines.Add(string.Empty);
        }

        return lines;
    }
}
