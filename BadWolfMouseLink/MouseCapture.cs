using System.Windows.Forms;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace BadWolfMouseLink;

// All input and hook callbacks run on a dedicated native message-pump thread.
internal sealed class MouseCapture : IDisposable
{
    private const int WmInput = 0x00FF, WmHotkey = 0x0312, WmShutdown = 0x8001;
    private const int HotkeyId = 1;
    private readonly Func<bool> _block;
    private readonly Action<MouseSample> _sample;
    private readonly Action _toggle;
    private readonly Action<string> _fault;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _thread;
    private IntPtr _window;
    private volatile bool _disposing;
    private volatile string? _error;
    public string? Error => _error;
    public bool Ready => _ready.IsSet && _error is null && !_disposing;

    public MouseCapture(Func<bool> block, Action<MouseSample> sample, Action toggle, Action<string> fault)
    {
        _block = block; _sample = sample; _toggle = toggle; _fault = fault;
        _thread = new Thread(Run) { IsBackground = true, Name = "MouseLink input capture", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Run()
    {
        CaptureWindow? window = null;
        IntPtr hook = IntPtr.Zero;
        bool rawRegistered = false, hotkeyRegistered = false;
        HookProc proc = Hook;
        try
        {
            window = new CaptureWindow(this);
            Interlocked.Exchange(ref _window, window.Handle);
            var device = new RawInputDevice { UsagePage = 1, Usage = 2, Flags = 0x00000100, Target = window.Handle };
            if (!RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<RawInputDevice>())) ThrowLastError("RegisterRawInputDevices");
            rawRegistered = true;
            // MOD_ALT | MOD_CONTROL | MOD_NOREPEAT, VK_F10.
            if (!RegisterHotKey(window.Handle, HotkeyId, 0x4003, 0x79)) ThrowLastError("RegisterHotKey Ctrl+Alt+F10");
            hotkeyRegistered = true;
            hook = SetWindowsHookEx(14, proc, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero) ThrowLastError("SetWindowsHookEx WH_MOUSE_LL");
            _ready.Set();
            if (!_disposing) System.Windows.Forms.Application.Run();
        }
        catch (Exception ex) { _error = ex.Message; _fault(ex.Message); }
        finally
        {
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            if (hotkeyRegistered && window is not null) UnregisterHotKey(window.Handle, HotkeyId);
            if (rawRegistered)
            {
                var device = new RawInputDevice { UsagePage = 1, Usage = 2, Flags = 1, Target = IntPtr.Zero };
                RegisterRawInputDevices(ref device, 1, (uint)Marshal.SizeOf<RawInputDevice>());
            }
            window?.DestroyHandle();
            Interlocked.Exchange(ref _window, IntPtr.Zero);
            if (!_disposing && _error is null) { _error = "Input capture stopped."; _fault(_error); }
            _ready.Set();
            GC.KeepAlive(proc);
        }
    }

    private IntPtr Hook(int code, IntPtr wParam, IntPtr lParam)
    {
        // Do not run network operations, marshal full structures or touch the GUI here.
        // Injected input is not blocked, only physical mouse messages.
        if (code >= 0 && !_disposing && _block() && (Marshal.ReadInt32(lParam, 12) & 1) == 0) return new IntPtr(1);
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    private unsafe void ReadRaw(IntPtr handle)
    {
        if (_disposing || !_block()) return;
        RawInput input = default;
        uint size = (uint)sizeof(RawInput);
        uint result = GetRawInputData(handle, 0x10000003, &input, ref size, (uint)sizeof(RawInputHeader));
        if (result == uint.MaxValue || result < (uint)sizeof(RawInput)) return;
        if (input.Header.Type != 0 || input.Header.Device == IntPtr.Zero) return;
        var mouse = input.Mouse;
        if ((mouse.Flags & 1) != 0)
        {
            // Fail open instead of misinterpreting absolute positions as deltas.
            _fault("Absolute pointing devices are not supported. Local control restored.");
            return;
        }
        ushort flags = (ushort)(mouse.ButtonFlags & Protocol.KnownFlags);
        if (mouse.X != 0 || mouse.Y != 0 || flags != 0)
            _sample(new MouseSample(mouse.X, mouse.Y, flags, unchecked((short)mouse.ButtonData)));
    }

    public void Dispose()
    {
        _disposing = true;
        IntPtr hwnd = Interlocked.CompareExchange(ref _window, IntPtr.Zero, IntPtr.Zero);
        if (hwnd != IntPtr.Zero) PostMessage(hwnd, WmShutdown, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(1500);
    }

    private sealed class CaptureWindow : NativeWindow
    {
        private readonly MouseCapture _owner;
        public CaptureWindow(MouseCapture owner)
        {
            _owner = owner;
            CreateHandle(new CreateParams { Caption = "BadWolfMouseLink.RawInput", Parent = new IntPtr(-3) });
        }
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == WmInput)
            {
                try { _owner.ReadRaw(message.LParam); }
                catch (Exception ex) { _owner._fault(ex.Message); }
                base.WndProc(ref message); // DefWindowProc performs required raw-input cleanup.
                return;
            }
            if (message.Msg == WmHotkey && message.WParam.ToInt32() == HotkeyId)
            {
                try { _owner._toggle(); } catch (Exception ex) { _owner._fault(ex.Message); }
                message.Result = IntPtr.Zero; return;
            }
            if (message.Msg == WmShutdown) { System.Windows.Forms.Application.ExitThread(); return; }
            base.WndProc(ref message);
        }
    }

    private static void ThrowLastError(string operation) => throw new Win32Exception(Marshal.GetLastWin32Error(), operation + " failed");
    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputDevice { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RawInputHeader { public uint Type, Size; public IntPtr Device, WParam; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct RawMouse
    {
        [FieldOffset(0)] public ushort Flags;
        [FieldOffset(4)] public ushort ButtonFlags;
        [FieldOffset(6)] public ushort ButtonData;
        [FieldOffset(12)] public int X;
        [FieldOffset(16)] public int Y;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct RawInput { public RawInputHeader Header; public RawMouse Mouse; }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(ref RawInputDevice device, uint count, uint size);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern unsafe uint GetRawInputData(IntPtr handle, uint command, void* data, ref uint size, uint headerSize);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? module);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);
}
