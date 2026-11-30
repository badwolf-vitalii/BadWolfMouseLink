using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BadWolfMouseLink;

internal sealed class NativeMouse : IMouseOutput
{
    private const uint MoveFlag = 0x0001, NoCoalesce = 0x2000;
    private readonly bool[] _held = new bool[5];
    private static readonly uint[] Down = [0x0002, 0x0008, 0x0020, 0x0080, 0x0080];
    private static readonly uint[] Up = [0x0004, 0x0010, 0x0040, 0x0100, 0x0100];
    private static readonly int[] ButtonKeys = [0x01, 0x02, 0x04, 0x05, 0x06];
    public bool HasHeldButtons => Array.Exists(_held, held => held);

    public static bool AnyButtonDown()
    {
        foreach (int key in ButtonKeys) if ((GetAsyncKeyState(key) & 0x8000) != 0) return true;
        return false;
    }

    public void Move(int x, int y) => Inject(MoveFlag | NoCoalesce, x, y, 0);

    public void Apply(ushort flags, short wheel)
    {
        for (int i = 0; i < 5; ++i)
        {
            if ((flags & (1 << (i * 2))) != 0) SetButton(i, true);
            if ((flags & (2 << (i * 2))) != 0) SetButton(i, false);
        }
        if ((flags & 0x0400) != 0) Inject(0x0800, 0, 0, unchecked((uint)(int)wheel));
        if ((flags & 0x0800) != 0) Inject(0x1000, 0, 0, unchecked((uint)(int)wheel));
    }

    public void ReleaseAll()
    {
        Exception? firstError = null;
        for (int i = 0; i < 5; ++i)
        {
            if (!_held[i]) continue;
            try { SetButton(i, false); }
            catch (Exception ex) { firstError ??= ex; }
        }
        if (firstError is not null) throw firstError;
    }

    private void SetButton(int index, bool pressed)
    {
        // Ignore unmatched releases and duplicate downs; only release buttons we own.
        if (_held[index] == pressed) return;
        uint data = index >= 3 ? (uint)(index - 2) : 0;
        Inject(pressed ? Down[index] : Up[index], 0, 0, data);
        _held[index] = pressed;
    }

    private static void Inject(uint flags, int x, int y, uint data)
    {
        var input = new Input { Type = 0, Mouse = new MouseInput { X = x, Y = y, Flags = flags, Data = data } };
        if (SendInput(1, ref input, Marshal.SizeOf<Input>()) != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SendInput failed (possibly a higher-integrity or secure window)");
    }

    // MOUSEINPUT is the largest member of the native INPUT union on x86 and x64.
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public MouseInput Mouse; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public UIntPtr ExtraInfo;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref Input input, int size);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
