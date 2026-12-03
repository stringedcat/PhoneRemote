using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PhoneRemote.Input;

/// <summary>
/// Thin wrapper over the Win32 SendInput API. Injects synthetic mouse and
/// keyboard events into the same input queue real hardware feeds, so every
/// application treats them as genuine device input.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class Win32Input
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    /// <summary>One notch of a physical scroll wheel.</summary>
    private const int WHEEL_DELTA = 120;

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial uint SendInput(uint nInputs, INPUT* pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    private static void Send(params INPUT[] inputs)
    {
        fixed (INPUT* p = inputs)
        {
            SendInput((uint)inputs.Length, p, sizeof(INPUT));
        }
    }

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0, uint data = 0) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } }
    };

    private static INPUT Key(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    /// <summary>Moves the cursor by a delta, relative to where it currently sits.</summary>
    public static void MoveBy(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        Send(Mouse(MOUSEEVENTF_MOVE, dx, dy));
    }

    public static void ButtonDown(MouseButton button) => Send(Mouse(button switch
    {
        MouseButton.Right => MOUSEEVENTF_RIGHTDOWN,
        MouseButton.Middle => MOUSEEVENTF_MIDDLEDOWN,
        _ => MOUSEEVENTF_LEFTDOWN
    }));

    public static void ButtonUp(MouseButton button) => Send(Mouse(button switch
    {
        MouseButton.Right => MOUSEEVENTF_RIGHTUP,
        MouseButton.Middle => MOUSEEVENTF_MIDDLEUP,
        _ => MOUSEEVENTF_LEFTUP
    }));

    public static void Click(MouseButton button)
    {
        ButtonDown(button);
        ButtonUp(button);
    }

    /// <summary>Scrolls vertically. <paramref name="notches"/> is in wheel clicks; positive scrolls up.</summary>
    public static void ScrollVertical(double notches) =>
        Send(Mouse(MOUSEEVENTF_WHEEL, data: unchecked((uint)(int)(notches * WHEEL_DELTA))));

    public static void ScrollHorizontal(double notches) =>
        Send(Mouse(MOUSEEVENTF_HWHEEL, data: unchecked((uint)(int)(notches * WHEEL_DELTA))));

    /// <summary>
    /// Types literal text. Uses KEYEVENTF_UNICODE so the character arrives
    /// independently of the host's keyboard layout -- accented and non-Latin
    /// characters land correctly without remapping.
    /// </summary>
    public static void TypeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;

        // Two INPUTs (down + up) per UTF-16 code unit. Surrogate pairs are sent
        // as their two units in order, which is what the API expects.
        var inputs = new INPUT[text.Length * 2];
        for (var i = 0; i < text.Length; i++)
        {
            inputs[i * 2] = Key(0, text[i], KEYEVENTF_UNICODE);
            inputs[i * 2 + 1] = Key(0, text[i], KEYEVENTF_UNICODE | KEYEVENTF_KEYUP);
        }
        Send(inputs);
    }

    /// <summary>Taps a virtual-key code (Enter, Backspace, arrows, media keys...).</summary>
    public static void TapKey(ushort virtualKey)
    {
        Send(Key(virtualKey, 0, 0), Key(virtualKey, 0, KEYEVENTF_KEYUP));
    }
}

internal enum MouseButton
{
    Left,
    Right,
    Middle
}
