using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace BadWolfMouseLink;

// A level-triggered Winsock read notification. Keep the event alive until the
// associated socket is closed. The sender waits on both this event and input.
internal sealed class SocketReadSignal : IDisposable
{
    private const int FdRead = 1;
    private readonly Socket _socket;
    private readonly EventWaitHandle _signal = new(false, EventResetMode.ManualReset);
    public WaitHandle Signal => _signal;

    public SocketReadSignal(Socket socket)
    {
        _socket = socket;
        if (WSAEventSelect(_socket.Handle, _signal.SafeWaitHandle.DangerousGetHandle(), FdRead) != 0)
        {
            int error = WSAGetLastError();
            _signal.Dispose();
            throw new SocketException(error);
        }
    }

    // Clear the recorded network events and reset the event atomically, BEFORE
    // draining the socket. Each recv re-enables FD_READ; arrivals during or
    // after the drain can therefore signal the next wait without a polling gap.
    public void ResetBeforeRead()
    {
        if (WSAEnumNetworkEvents(_socket.Handle, _signal.SafeWaitHandle.DangerousGetHandle(), out _) != 0)
            throw new SocketException(WSAGetLastError());
    }

    public void Dispose() => _signal.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct NetworkEvents
    {
        public int Events;
        public fixed int ErrorCodes[10];
    }

    [DllImport("Ws2_32.dll", ExactSpelling = true)]
    private static extern int WSAEventSelect(IntPtr socket, IntPtr eventHandle, int networkEvents);

    [DllImport("Ws2_32.dll", ExactSpelling = true)]
    private static extern int WSAEnumNetworkEvents(IntPtr socket, IntPtr eventHandle, out NetworkEvents networkEvents);

    [DllImport("Ws2_32.dll", ExactSpelling = true)]
    private static extern int WSAGetLastError();
}
