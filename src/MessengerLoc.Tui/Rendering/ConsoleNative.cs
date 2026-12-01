using System.Runtime.InteropServices;
using System.Text;

namespace MessengerLoc.Tui.Rendering;

/// <summary>
/// Enables ANSI/VT100 TrueColor processing, console mouse input, and manages alternate screen lifecycle.
/// </summary>
public sealed class ConsoleNative : IDisposable
{
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;

    private const uint EnableProcessedOutput = 0x0001;
    private const uint EnableVirtualTerminalProcessing = 0x0004;

    private const uint EnableMouseInput = 0x0010;
    private const uint EnableQuickEditMode = 0x0040;
    private const uint EnableExtendedFlags = 0x0080;
    private const uint EnableVirtualTerminalInput = 0x0200;

    private readonly bool _originalTreatControlCAsInput;
    private readonly IntPtr _stdInHandle;
    private readonly bool _hasOriginalInputMode;
    private readonly uint _originalInputMode;
    private bool _disposed;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    public ConsoleNative()
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        if (OperatingSystem.IsWindows())
        {
            var outHandle = GetStdHandle(StdOutputHandle);
            if (outHandle != IntPtr.Zero && GetConsoleMode(outHandle, out var outMode))
            {
                SetConsoleMode(outHandle, outMode | EnableProcessedOutput | EnableVirtualTerminalProcessing);
            }

            _stdInHandle = GetStdHandle(StdInputHandle);
            if (_stdInHandle != IntPtr.Zero &&
                _stdInHandle != new IntPtr(-1) &&
                GetConsoleMode(_stdInHandle, out _originalInputMode))
            {
                _hasOriginalInputMode = true;
                var newInMode = (_originalInputMode | EnableMouseInput | EnableExtendedFlags)
                    & ~(EnableQuickEditMode | EnableVirtualTerminalInput);
                SetConsoleMode(_stdInHandle, newInMode);
            }
        }

        _originalTreatControlCAsInput = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;

        // Enter alternate screen buffer, hide hardware cursor, enable SGR mouse on Unix/VT terminals, clear screen.
        Console.Write(OperatingSystem.IsWindows()
            ? "\x1b[?1049h\x1b[?25l\x1b[2J\x1b[H"
            : "\x1b[?1049h\x1b[?25l\x1b[?1000h\x1b[?1006h\x1b[2J\x1b[H");
    }

    public void Dispose()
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

        Console.TreatControlCAsInput = _originalTreatControlCAsInput;
        Console.Write(OperatingSystem.IsWindows()
            ? "\x1b[0m\x1b[?25h\x1b[?1049l"
            : "\x1b[0m\x1b[?1006l\x1b[?1000l\x1b[?25h\x1b[?1049l");
    }
}
