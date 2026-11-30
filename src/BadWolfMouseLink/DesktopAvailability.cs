using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BadWolfMouseLink;

// Observe the active input desktop; never switch to it or inject into a secure desktop.
// A denied handle or unreadable desktop name is treated as unavailable.
internal sealed class DesktopAvailability
{
    private const uint DesktopReadObjects = 0x0001;
    private const int UoiName = 2;
    private readonly string? _threadDesktop = GetName(GetThreadDesktop(GetCurrentThreadId()));
    private long _checkedAt;
    private bool _available;

    public bool IsAvailable => _checkedAt == 0 || Stopwatch.GetElapsedTime(_checkedAt).TotalMilliseconds >= 20
        ? CheckNow() : _available;

    public bool CheckNow()
    {
        _checkedAt = Stopwatch.GetTimestamp();
        _available = false;
        if (_threadDesktop is null) return false;
        IntPtr desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            _available = string.Equals(_threadDesktop, GetName(desktop), StringComparison.OrdinalIgnoreCase);
            return _available;
        }
        finally { CloseDesktop(desktop); }
    }

    private static string? GetName(IntPtr desktop)
    {
        if (desktop == IntPtr.Zero) return null;
        var name = new StringBuilder(256);
        return GetUserObjectInformation(desktop, UoiName, name, (uint)(name.Capacity * sizeof(char)), out _)
            ? name.ToString() : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint desiredAccess);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, uint length, out uint needed);
}
