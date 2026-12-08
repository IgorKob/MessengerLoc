using System.Runtime.InteropServices;
using System.Text;

namespace MessengerLoc.Tui.Rendering;

/// <summary>
/// Enables ANSI/VT100 TrueColor processing, console mouse input, and manages alternate screen lifecycle.
/// When running in legacy conhost.exe, prefers the installed Cascadia Mono font so box-drawing and status glyphs render cleanly.
/// </summary>
public sealed class ConsoleNative : IDisposable
{
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;

    private const uint EnableProcessedOutput = 0x0001;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    private const uint EnableMouseInput = 0x0010;
    private const uint EnableWindowInput = 0x0008;
    private const uint EnableQuickEditMode = 0x0040;
    private const uint EnableExtendedFlags = 0x0080;
    private const uint EnableVirtualTerminalInput = 0x0200;

    private readonly bool _canRestoreTreatControlC;
    private readonly bool _originalTreatControlCAsInput;
    private readonly IntPtr _stdInHandle;
    private readonly IntPtr _stdOutHandle;
    private readonly bool _hasOriginalInputMode;
    private readonly uint _originalInputMode;
    private readonly bool _hasOriginalOutputMode;
    private readonly uint _originalOutputMode;
    private readonly bool _hasOriginalFont;
    private readonly ConsoleFontInfoEx _originalFont;
    private bool _disposed;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", EntryPoint = "GetCurrentConsoleFontEx", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetCurrentConsoleFontEx(
        IntPtr hConsoleOutput,
        bool bMaximumWindow,
        ref ConsoleFontInfoEx lpConsoleCurrentFontEx);

    [DllImport("kernel32.dll", EntryPoint = "SetCurrentConsoleFontEx", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetCurrentConsoleFontEx(
        IntPtr hConsoleOutput,
        bool bMaximumWindow,
        ref ConsoleFontInfoEx lpConsoleCurrentFontEx);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct ConsoleFontInfoEx
    {
        public uint cbSize;
        public uint nFont;
        public short dwFontSizeX;
        public short dwFontSizeY;
        public uint FontFamily;
        public uint FontWeight;
        public fixed char FaceName[32];
    }

    public ConsoleNative()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        if (OperatingSystem.IsWindows())
        {
            _stdOutHandle = GetStdHandle(StdOutputHandle);
            if (_stdOutHandle != IntPtr.Zero &&
                _stdOutHandle != new IntPtr(-1) &&
                GetConsoleMode(_stdOutHandle, out _originalOutputMode))
            {
                _hasOriginalOutputMode = true;
                SetConsoleMode(_stdOutHandle, _originalOutputMode | EnableProcessedOutput | EnableVirtualTerminalProcessing);

                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WT_SESSION")) &&
                    string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TERM_PROGRAM")) &&
                    TryApplyConhostFont(_stdOutHandle, "Cascadia Mono", out var originalFont))
                {
                    _hasOriginalFont = true;
                    _originalFont = originalFont;
                }
            }

            _stdInHandle = GetStdHandle(StdInputHandle);
            if (_stdInHandle != IntPtr.Zero &&
                _stdInHandle != new IntPtr(-1) &&
                GetConsoleMode(_stdInHandle, out _originalInputMode))
            {
                _hasOriginalInputMode = true;
                var newInMode = (_originalInputMode | EnableMouseInput | EnableWindowInput | EnableExtendedFlags)
                    & ~(EnableQuickEditMode | EnableVirtualTerminalInput);
                SetConsoleMode(_stdInHandle, newInMode);
            }
        }

        if (!Console.IsInputRedirected)
        {
            try
            {
                _originalTreatControlCAsInput = Console.TreatControlCAsInput;
                Console.TreatControlCAsInput = true;
                _canRestoreTreatControlC = true;
            }
            catch
            {
                // Ignore if console handle does not support TreatControlCAsInput.
            }
        }

        // Enter alternate screen buffer, hide hardware cursor, enable SGR mouse on Unix/VT terminals, clear screen.
        Console.Write(OperatingSystem.IsWindows()
            ? "\x1b[?1049h\x1b[?25l\x1b[2J\x1b[H"
            : "\x1b[?1049h\x1b[?25l\x1b[?1000h\x1b[?1006h\x1b[2J\x1b[H");
    }

    private static unsafe bool TryApplyConhostFont(IntPtr outHandle, string faceName, out ConsoleFontInfoEx previous)
    {
        var current = new ConsoleFontInfoEx { cbSize = (uint)sizeof(ConsoleFontInfoEx) };
        if (!GetCurrentConsoleFontEx(outHandle, false, ref current))
        {
            previous = default;
            return false;
        }

        previous = current;
        var currentFace = new string(current.FaceName).TrimEnd('\0');
        if (currentFace.Contains("Cascadia", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var next = new ConsoleFontInfoEx
        {
            cbSize = (uint)sizeof(ConsoleFontInfoEx),
            dwFontSizeY = current.dwFontSizeY > 0 ? current.dwFontSizeY : (short)16,
            FontFamily = 0x36, // FF_MODERN | FIXED_PITCH
            FontWeight = 400
        };

        var span = faceName.AsSpan(0, Math.Min(faceName.Length, 31));
        for (var i = 0; i < span.Length; i++)
        {
            next.FaceName[i] = span[i];
        }

        return SetCurrentConsoleFontEx(outHandle, false, ref next);
    }

    public unsafe void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hasOriginalInputMode)
        {
            SetConsoleMode(_stdInHandle, _originalInputMode);
        }

        if (_hasOriginalOutputMode)
        {
            SetConsoleMode(_stdOutHandle, _originalOutputMode);
        }

        if (_hasOriginalFont)
        {
            var prev = _originalFont;
            prev.cbSize = (uint)sizeof(ConsoleFontInfoEx);
            SetCurrentConsoleFontEx(_stdOutHandle, false, ref prev);
        }

        if (_canRestoreTreatControlC)
        {
            try
            {
                Console.TreatControlCAsInput = _originalTreatControlCAsInput;
            }
            catch
            {
                // Ignore restore errors on shutdown.
            }
        }
        Console.Write(OperatingSystem.IsWindows()
            ? "\x1b[0m\x1b[?25h\x1b[?1049l"
            : "\x1b[0m\x1b[?1006l\x1b[?1000l\x1b[?25h\x1b[?1049l");
    }
}
