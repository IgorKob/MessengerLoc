using System.Runtime.InteropServices;

namespace MessengerLoc.Tui.Rendering;

public enum MouseAction
{
    LeftClick,
    RightClick,
    WheelUp,
    WheelDown
}

public abstract record InputEvent;
public sealed record KeyInputEvent(ConsoleKeyInfo Key) : InputEvent;
public sealed record MouseInputEvent(int X, int Y, MouseAction Action) : InputEvent;
public sealed record ResizeInputEvent : InputEvent;

/// <summary>
/// Cross-platform console input reader supporting keyboard and mouse events.
/// Uses Win32 ReadConsoleInputW on Windows (reliable across Windows Terminal, Conhost, VS Code)
/// and ANSI SGR mouse sequence parsing on Unix terminals.
/// </summary>
public sealed class InputReader
{
    private const int StdInputHandle = -10;
    private const ushort KeyEventType = 0x0001;
    private const ushort MouseEventType = 0x0002;
    private const ushort WindowBufferSizeEventType = 0x0004;

    private const uint MouseMoved = 0x0001;
    private const uint MouseWheeled = 0x0004;
    private const uint FromLeft1stButtonPressed = 0x0001;
    private const uint RightmostButtonPressed = 0x0002;

    private const uint RightAltPressed = 0x0001;
    private const uint LeftAltPressed = 0x0002;
    private const uint RightCtrlPressed = 0x0004;
    private const uint LeftCtrlPressed = 0x0008;
    private const uint ShiftPressed = 0x0010;

    private readonly IntPtr _stdInHandle;
    private readonly bool _useWin32;
    private bool _prevLeftDown;
    private bool _prevRightDown;

    public InputReader()
    {
        if (OperatingSystem.IsWindows() && !Console.IsInputRedirected)
        {
            _stdInHandle = GetStdHandle(StdInputHandle);
            _useWin32 = _stdInHandle != IntPtr.Zero && _stdInHandle != new IntPtr(-1);
        }
    }

    public List<InputEvent> PollEvents()
    {
        var events = new List<InputEvent>();
        if (_useWin32)
        {
            PollWin32Events(events);
        }
        else if (!Console.IsInputRedirected)
        {
            PollUnixEvents(events);
        }

        return events;
    }

    private void PollWin32Events(List<InputEvent> events)
    {
        if (!GetNumberOfConsoleInputEvents(_stdInHandle, out var available) || available == 0)
        {
            return;
        }

        var toRead = Math.Min(available, 64u);
        var buffer = new InputRecord[toRead];
        if (!ReadConsoleInputW(_stdInHandle, buffer, toRead, out var readCount))
        {
            return;
        }

        for (var i = 0; i < readCount; i++)
        {
            ref readonly var rec = ref buffer[i];
            switch (rec.EventType)
            {
                case KeyEventType:
                    if (TryConvertKey(rec.KeyEvent, out var keyInfo))
                    {
                        events.Add(new KeyInputEvent(keyInfo));
                    }

                    break;

                case MouseEventType:
                    ConvertMouse(rec.MouseEvent, events);
                    break;

                case WindowBufferSizeEventType:
                    events.Add(new ResizeInputEvent());
                    break;
            }
        }
    }

    private static bool TryConvertKey(in KeyEventRecord key, out ConsoleKeyInfo keyInfo)
    {
        keyInfo = default;
        if (key.KeyDown == 0)
        {
            return false;
        }

        // Skip standalone modifier key presses (Shift, Ctrl, Alt, CapsLock, NumLock).
        if (key.VirtualKeyCode is 0x10 or 0x11 or 0x12 or 0x14 or 0x90 or 0x91)
        {
            return false;
        }

        var shift = (key.ControlKeyState & ShiftPressed) != 0;
        var alt = (key.ControlKeyState & (LeftAltPressed | RightAltPressed)) != 0;
        var ctrl = (key.ControlKeyState & (LeftCtrlPressed | RightCtrlPressed)) != 0;

        // AltGr on international keyboards sets RightAlt + LeftCtrl simultaneously; avoid treating printable chars as Ctrl+Alt.
        if ((key.ControlKeyState & (RightAltPressed | LeftCtrlPressed)) == (RightAltPressed | LeftCtrlPressed) &&
            key.UnicodeChar != 0)
        {
            ctrl = false;
            alt = false;
        }

        var consoleKey = Enum.IsDefined(typeof(ConsoleKey), (int)key.VirtualKeyCode)
            ? (ConsoleKey)key.VirtualKeyCode
            : ConsoleKey.None;

        keyInfo = new ConsoleKeyInfo((char)key.UnicodeChar, consoleKey, shift, alt, ctrl);
        return true;
    }

    private void ConvertMouse(in MouseEventRecord mouse, List<InputEvent> events)
    {
        var x = mouse.Position.X;
        var y = mouse.Position.Y;

        if ((mouse.EventFlags & MouseWheeled) != 0)
        {
            var delta = unchecked((short)(mouse.ButtonState >> 16));
            if (delta > 0)
            {
                events.Add(new MouseInputEvent(x, y, MouseAction.WheelUp));
            }
            else if (delta < 0)
            {
                events.Add(new MouseInputEvent(x, y, MouseAction.WheelDown));
            }

            return;
        }

        if ((mouse.EventFlags & MouseMoved) != 0)
        {
            return;
        }

        var leftDown = (mouse.ButtonState & FromLeft1stButtonPressed) != 0;
        var rightDown = (mouse.ButtonState & RightmostButtonPressed) != 0;

        if (leftDown && !_prevLeftDown)
        {
            events.Add(new MouseInputEvent(x, y, MouseAction.LeftClick));
        }

        if (rightDown && !_prevRightDown)
        {
            events.Add(new MouseInputEvent(x, y, MouseAction.RightClick));
        }

        _prevLeftDown = leftDown;
        _prevRightDown = rightDown;
    }

    private static void PollUnixEvents(List<InputEvent> events)
    {
        while (Console.KeyAvailable)
        {
            var first = Console.ReadKey(intercept: true);
            if (first.Key == ConsoleKey.Escape && Console.KeyAvailable)
            {
                var next = Console.ReadKey(intercept: true);
                if (next.KeyChar == '[' && Console.KeyAvailable)
                {
                    var third = Console.ReadKey(intercept: true);
                    if (third.KeyChar == '<')
                    {
                        if (TryReadSgrMouse(out var mouseEvent))
                        {
                            events.Add(mouseEvent);
                            continue;
                        }
                    }

                    events.Add(new KeyInputEvent(first));
                    events.Add(new KeyInputEvent(next));
                    events.Add(new KeyInputEvent(third));
                    continue;
                }

                events.Add(new KeyInputEvent(first));
                events.Add(new KeyInputEvent(next));
                continue;
            }

            events.Add(new KeyInputEvent(first));
        }
    }

    private static bool TryReadSgrMouse(out MouseInputEvent mouseEvent)
    {
        mouseEvent = new MouseInputEvent(0, 0, MouseAction.LeftClick);
        var buf = new List<char>(24);
        var terminator = '\0';

        for (var i = 0; i < 32; i++)
        {
            if (!Console.KeyAvailable)
            {
                Thread.Sleep(1);
                if (!Console.KeyAvailable)
                {
                    break;
                }
            }

            var k = Console.ReadKey(intercept: true);
            if (k.KeyChar is 'M' or 'm')
            {
                terminator = k.KeyChar;
                break;
            }

            buf.Add(k.KeyChar);
        }

        if (terminator == '\0')
        {
            return false;
        }

        var parts = new string([.. buf]).Split(';');
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], out var cb) ||
            !int.TryParse(parts[1], out var cx) ||
            !int.TryParse(parts[2], out var cy))
        {
            return false;
        }

        var x = Math.Max(0, cx - 1);
        var y = Math.Max(0, cy - 1);

        if (cb == 64)
        {
            mouseEvent = new MouseInputEvent(x, y, MouseAction.WheelUp);
            return true;
        }

        if (cb == 65)
        {
            mouseEvent = new MouseInputEvent(x, y, MouseAction.WheelDown);
            return true;
        }

        if ((cb & 32) != 0)
        {
            // Mouse motion/drag event; ignore as discrete click.
            return false;
        }

        if (terminator == 'M' && (cb & 3) == 0)
        {
            mouseEvent = new MouseInputEvent(x, y, MouseAction.LeftClick);
            return true;
        }

        if (terminator == 'M' && (cb & 3) == 2)
        {
            mouseEvent = new MouseInputEvent(x, y, MouseAction.RightClick);
            return true;
        }

        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNumberOfConsoleInputEvents(IntPtr hConsoleInput, out uint lpcNumberOfEvents);

    [DllImport("kernel32.dll", EntryPoint = "ReadConsoleInputW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ReadConsoleInputW(
        IntPtr hConsoleInput,
        [Out] InputRecord[] lpBuffer,
        uint nLength,
        out uint lpNumberOfEventsRead);

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct KeyEventRecord
    {
        public int KeyDown;
        public ushort RepeatCount;
        public ushort VirtualKeyCode;
        public ushort VirtualScanCode;
        public ushort UnicodeChar;
        public uint ControlKeyState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseEventRecord
    {
        public Coord Position;
        public uint ButtonState;
        public uint ControlKeyState;
        public uint EventFlags;
    }

    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
    private struct InputRecord
    {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public KeyEventRecord KeyEvent;
        [FieldOffset(4)] public MouseEventRecord MouseEvent;
    }
}
