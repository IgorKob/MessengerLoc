using System.Runtime.InteropServices;
using System.Text;

namespace MessengerLoc.Tui.Rendering;

/// <summary>
/// Enables ANSI/VT100 TrueColor processing on Windows consoles and manages alternate screen lifecycle.
/// </summary>
public sealed class ConsoleNative : IDisposable
{
    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;
    private const uint EnableProcessedOutput = 0x0001;

    private readonly bool _originalTreatControlCAsInput;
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
            var handle = GetStdHandle(StdOutputHandle);
            if (handle != IntPtr.Zero && GetConsoleMode(handle, out var mode))
            {
                SetConsoleMode(handle, mode | EnableProcessedOutput | EnableVirtualTerminalProcessing);
            }
        }

        _originalTreatControlCAsInput = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;

        // Enter alternate screen buffer, hide hardware cursor, clear screen.
        Console.Write("\x1b[?1049h\x1b[?25l\x1b[2J\x1b[H");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Console.TreatControlCAsInput = _originalTreatControlCAsInput;
        Console.Write("\x1b[0m\x1b[?25h\x1b[?1049l");
    }
}
