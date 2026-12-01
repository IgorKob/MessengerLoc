using System.Text;

namespace MessengerLoc.Tui.Rendering;

[Flags]
public enum CellStyle : byte
{
    None = 0,
    Bold = 1,
    Dim = 2,
    Italic = 4
}

public readonly record struct Cell(char Glyph, RgbColor Fg, RgbColor Bg, CellStyle Style = CellStyle.None);

/// <summary>
/// Double-buffered terminal cell grid with line-level and attribute-coalesced ANSI diff rendering.
/// Eliminates screen flicker on updates.
/// </summary>
public sealed class CellBuffer
{
    private Cell[] _back = [];
    private Cell[] _front = [];
    private readonly StringBuilder _sb = new(8192);
    private bool _forceFullRedraw = true;

    public int Width { get; private set; }
    public int Height { get; private set; }

    public void EnsureSize(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);

        if (width == Width && height == Height)
        {
            return;
        }

        Width = width;
        Height = height;
        var len = width * height;
        _back = new Cell[len];
        _front = new Cell[len];
        _forceFullRedraw = true;
        Clear(Theme.TextPrimary, Theme.BgBase);
    }

    public void Clear(RgbColor fg, RgbColor bg)
    {
        Array.Fill(_back, new Cell(' ', fg, bg));
    }

    public void InvalidateAll() => _forceFullRedraw = true;

    public void SetCell(int x, int y, char ch, RgbColor fg, RgbColor bg, CellStyle style = CellStyle.None)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
        {
            return;
        }

        if (char.IsControl(ch))
        {
            ch = ' ';
        }

        _back[(y * Width) + x] = new Cell(ch, fg, bg, style);
    }

    public Cell GetCell(int x, int y)
    {
        if ((uint)x >= (uint)Width || (uint)y >= (uint)Height)
        {
            return new Cell(' ', Theme.TextPrimary, Theme.BgBase);
        }

        return _back[(y * Width) + x];
    }

    public void Flush()
    {
        _sb.Clear();

        for (var y = 0; y < Height; y++)
        {
            var rowOffset = y * Width;
            var rowDirty = _forceFullRedraw;

            if (!rowDirty)
            {
                for (var x = 0; x < Width; x++)
                {
                    if (_back[rowOffset + x] != _front[rowOffset + x])
                    {
                        rowDirty = true;
                        break;
                    }
                }
            }

            if (!rowDirty)
            {
                continue;
            }

            _sb.Append("\x1b[").Append(y + 1).Append(";1H");

            RgbColor? activeFg = null;
            RgbColor? activeBg = null;
            CellStyle? activeStyle = null;

            for (var x = 0; x < Width; x++)
            {
                var cell = _back[rowOffset + x];
                _front[rowOffset + x] = cell;

                if (activeStyle != cell.Style)
                {
                    _sb.Append("\x1b[0m");
                    if (cell.Style.HasFlag(CellStyle.Bold)) _sb.Append("\x1b[1m");
                    if (cell.Style.HasFlag(CellStyle.Dim)) _sb.Append("\x1b[2m");
                    if (cell.Style.HasFlag(CellStyle.Italic)) _sb.Append("\x1b[3m");
                    activeStyle = cell.Style;
                    activeFg = null;
                    activeBg = null;
                }

                if (activeFg != cell.Fg)
                {
                    _sb.Append("\x1b[38;2;")
                       .Append(cell.Fg.R).Append(';')
                       .Append(cell.Fg.G).Append(';')
                       .Append(cell.Fg.B).Append('m');
                    activeFg = cell.Fg;
                }

                if (activeBg != cell.Bg)
                {
                    _sb.Append("\x1b[48;2;")
                       .Append(cell.Bg.R).Append(';')
                       .Append(cell.Bg.G).Append(';')
                       .Append(cell.Bg.B).Append('m');
                    activeBg = cell.Bg;
                }

                _sb.Append(cell.Glyph);
            }
        }

        _forceFullRedraw = false;

        if (_sb.Length > 0)
        {
            _sb.Append("\x1b[0m");
            Console.Write(_sb.ToString());
        }
    }
}
