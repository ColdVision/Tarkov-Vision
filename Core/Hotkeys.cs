using System.Runtime.InteropServices;

namespace TarkovVision.Core;

internal record Hotkey(uint Modifiers, int Key)
{
    internal const int KeypadEnter = 0x10D;
    private bool IsDigit => Key is >= (int)Keys.D0 and <= (int)Keys.D9;
    internal bool IsKeypad => Key is >= (int)Keys.NumPad0 and <= (int)Keys.Divide or KeypadEnter;
    internal bool UsesPhysicalInput => IsKeypad || IsDigit && Modifiers == 0;
    internal bool IsValid => (Modifiers & ~15U) == 0 && (IsDigit || IsKeypad
        || Modifiers != 0 && Key is >= (int)Keys.A and <= (int)Keys.Z
            or >= (int)Keys.F1 and <= (int)Keys.F24
            or (int)Keys.Pause or (int)Keys.Scroll or (int)Keys.Oemtilde);

    internal static Hotkey DefaultToggle => new(3, (int)Keys.T); // Ctrl+Alt+T

    internal static int PhysicalKey(int key, uint scanCode, bool extended)
    {
        if (extended)
            return key == (int)Keys.Return && scanCode == 0x1C ? KeypadEnter : key;

        return (scanCode, (Keys)key) switch
        {
            (0x52, Keys.Insert) => (int)Keys.NumPad0,
            (0x4F, Keys.End) => (int)Keys.NumPad1,
            (0x50, Keys.Down) => (int)Keys.NumPad2,
            (0x51, Keys.PageDown) => (int)Keys.NumPad3,
            (0x4B, Keys.Left) => (int)Keys.NumPad4,
            (0x4C, Keys.Clear) => (int)Keys.NumPad5,
            (0x4D, Keys.Right) => (int)Keys.NumPad6,
            (0x47, Keys.Home) => (int)Keys.NumPad7,
            (0x48, Keys.Up) => (int)Keys.NumPad8,
            (0x49, Keys.PageUp) => (int)Keys.NumPad9,
            (0x53, Keys.Delete) => (int)Keys.Decimal,
            _ => key
        };
    }

    public override string ToString()
    {
        string key = Key switch
        {
            >= (int)Keys.D0 and <= (int)Keys.D9 => (Key - (int)Keys.D0).ToString(),
            >= (int)Keys.NumPad0 and <= (int)Keys.NumPad9 => $"NumPad {Key - (int)Keys.NumPad0}",
            KeypadEnter => "NumPad Enter",
            (int)Keys.Multiply => "NumPad *",
            (int)Keys.Add => "NumPad +",
            (int)Keys.Subtract => "NumPad −",
            (int)Keys.Divide => "NumPad /",
            (int)Keys.Decimal => "NumPad .",
            (int)Keys.Separator => "NumPad Separator",
            (int)Keys.Oemtilde => "~",
            _ => ((Keys)Key).ToString()
        };
        return ((Modifiers & 8) != 0 ? "Win+" : "")
            + ((Modifiers & 2) != 0 ? "Ctrl+" : "")
            + ((Modifiers & 1) != 0 ? "Alt+" : "")
            + ((Modifiers & 4) != 0 ? "Shift+" : "") + key;
    }
}

internal sealed class PhysicalModifiers
{
    private static readonly int[] KeysBySide = [0xA4, 0xA5, 0xA2, 0xA3, 0xA0, 0xA1, 0x5B, 0x5C];
    private uint down;

    internal PhysicalModifiers(Func<int, bool> initialState)
    {
        for (int i = 0; i < KeysBySide.Length; i++)
            if (initialState(KeysBySide[i]))
                down |= 1U << i;
    }

    internal uint Value => ((down & 0x03) != 0 ? 1U : 0U)
        | ((down & 0x0C) != 0 ? 2U : 0U)
        | ((down & 0x30) != 0 ? 4U : 0U)
        | ((down & 0xC0) != 0 ? 8U : 0U);

    internal bool Update(int key, uint scanCode, bool extended, bool up)
    {
        key = key switch
        {
            0x10 => (scanCode & 0xFF) == 0x36 ? 0xA1 : 0xA0,
            0x11 => extended ? 0xA3 : 0xA2,
            0x12 => extended ? 0xA5 : 0xA4,
            _ => key
        };
        int index = Array.IndexOf(KeysBySide, key);
        if (index < 0)
            return false;
        if (index is 4 or 5 && ((scanCode & 0x200) != 0 || extended))
            return true;
        uint mask = 1U << index;
        down = up ? down & ~mask : down | mask;
        return true;
    }
}

internal sealed class PhysicalShortcuts : IDisposable
{
    internal const int MessageId = 0x8001;
    internal const int CaptureMessageId = 0x8002;
    private readonly Callback callback;
    private readonly nint handle;
    private readonly Dictionary<(uint Modifiers, int Key), int> bindings;
    private readonly Func<bool> editing;
    private readonly bool capture;
    private readonly PhysicalModifiers modifierState = new(Down);
    private readonly HashSet<uint> held = [];
    private bool captureQueued;
    private nint hook;

    internal PhysicalShortcuts(nint handle, Dictionary<(uint Modifiers, int Key), int> bindings, Func<bool> editing,
        bool capture = false)
    {
        this.handle = handle;
        this.bindings = bindings;
        this.editing = editing;
        this.capture = capture;
        callback = OnKey;
        hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
        if (hook == 0)
            throw new InvalidOperationException(Language.Text(
                "Windows не разрешила подключить обработчик сочетаний.",
                "Windows did not allow the keyboard shortcut handler to be installed."));
    }

    private nint OnKey(int code, nint message, nint data)
    {
        if (code == 0 && (long)message is 0x100 or 0x101 or 0x104 or 0x105)
        {
            var input = Marshal.PtrToStructure<KeyInput>(data);
            bool extended = (input.Flags & 1) != 0;
            bool up = (input.Flags & 0x80) != 0;
            if (modifierState.Update((int)input.Key, input.ScanCode, extended, up))
                return CallNextHookEx(0, code, message, data);
            int key = Hotkey.PhysicalKey((int)input.Key, input.ScanCode, extended);
            uint physical = (input.ScanCode << 10) | (extended ? 512U : 0U) | (uint)(input.ScanCode == 0 ? key : 0);
            if (up ? held.Remove(physical) : held.Contains(physical))
                return 1;
            if (!up)
            {
                uint modifiers = modifierState.Value;
                nint packed = (nint)(((uint)key << 16) | modifiers);
                bool matched = capture
                    ? !captureQueued && GetForegroundWindow() == handle && new Hotkey(modifiers, key).IsValid
                        && PostMessage(handle, CaptureMessageId, 0, packed)
                    : bindings.TryGetValue((modifiers, key), out int id)
                        && (modifiers != 0 || GetForegroundWindow() != handle || !editing())
                        && PostMessage(handle, MessageId, id, packed);
                if (matched)
                {
                    captureQueued = capture;
                    held.Add(physical);
                    if ((modifiers & 8) != 0)
                    {
                        KeyEvent(0xE8, 0, 0, 0);
                        KeyEvent(0xE8, 0, 2, 0);
                    }
                    return 1;
                }
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    private static bool Down(int key) => GetAsyncKeyState(key) < 0;

    public void Dispose()
    {
        if (hook != 0)
        {
            UnhookWindowsHookEx(hook);
            hook = 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput { public uint Key, ScanCode, Flags, Time; public nuint Extra; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint Callback(int code, nint message, nint data);
    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW")]
    private static extern nint SetWindowsHookEx(int kind, Callback callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", EntryPoint = "keybd_event")]
    private static extern void KeyEvent(byte key, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(nint handle, int message, nint parameter, nint data);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? module);
}
