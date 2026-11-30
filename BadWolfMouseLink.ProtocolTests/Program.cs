using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BadWolfMouseLink;

var tests = new (string Name, Action Test)[]
{
    ("Lost movement datagrams", LostMovement),
    ("Lost down and up recovered at correct positions", RecoverClicks),
    ("Repeated snapshot does not repeat clicks or scroll", DuplicateEdges),
    ("Out-of-order data discarded by sequence", Reorder),
    ("Acknowledged history is removed", AckHistory),
    ("Missing event history rejected", RejectGap),
    ("Malformed edge flags rejected", RejectFlags),
    ("Authenticated packet round trip and tamper rejection", Authentication),
    ("History limit and maximum datagram size", HistoryLimit),
    ("Wheel direction and X button flags", WheelAndXButtons),
    ("Pause message authenticated", AuthenticatePause),
    ("Suspension is sticky until a new session", StickyPause),
    ("Fresh session does not replay paused input", FreshSession)
};
foreach (var test in tests)
{
    test.Test();
    Console.WriteLine($"PASS {test.Name}");
}
Console.WriteLine($"All {tests.Length} protocol tests passed.");
if (OperatingSystem.IsWindows())
{
    SocketReadWakeup();
    Console.WriteLine("PASS Winsock UDP read wakeup and rearm");
}
else Console.WriteLine("SKIP Winsock UDP read wakeup (requires Windows)");

static void SocketReadWakeup()
{
    using var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    using var transmitter = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    receiver.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    transmitter.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    receiver.Connect(transmitter.LocalEndPoint!);
    transmitter.Connect(receiver.LocalEndPoint!);
    receiver.Blocking = false;
    var signal = new SocketReadSignal(receiver);
    using var input = new AutoResetEvent(false);
    WaitHandle[] handles = [input, signal.Signal];
    var buffer = new byte[8];
    try
    {
        input.Set();
        Check(WaitHandle.WaitAny(handles, 2000) == 0);
        for (byte value = 1; value <= 5; ++value)
        {
            Check(transmitter.Send(new byte[] { value }) == 1);
            Read(value);
        }
        Check(transmitter.Send(new byte[] { 10 }) == 1);
        Check(transmitter.Send(new byte[] { 11 }) == 1);
        Read(10);
        Read(11);
        signal.ResetBeforeRead();
        Check(!signal.Signal.WaitOne(0));
    }
    finally
    {
        // Socket must close before the event associated with it.
        try { receiver.Dispose(); }
        finally { signal.Dispose(); }
    }

    void Read(byte expected)
    {
        Check(WaitHandle.WaitAny(handles, 2000) == 1);
        signal.ResetBeforeRead();
        Check(receiver.Poll(0, SelectMode.SelectRead));
        Check(receiver.Receive(buffer) == 1 && buffer[0] == expected);
    }
}

static void LostMovement()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(10, -5, 0, 0)); // dropped
    t.Add(new(-2, 20, 0, 0));
    Check(r.Apply(Snapshot(t)) && output.X == 8 && output.Y == 15);
    t.Add(new(2, 1, 0, 0));
    Check(r.Apply(Snapshot(t)) && output.X == 10 && output.Y == 16);
}
static void RecoverClicks()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(10, 0, 0x0001, 0)); // down lost
    t.Add(new(20, 0, 0x0002, 0)); // up lost
    t.Add(new(30, 0, 0, 0));
    Check(r.Apply(Snapshot(t)));
    Check(output.X == 60 && r.LastEdge == 2 && output.Edges.SequenceEqual(new[] { (10, 0, (ushort)1, (short)0), (30, 0, (ushort)2, (short)0) }));
}
static void DuplicateEdges()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(1, 2, 1, 0)); t.Add(new(0, 0, 2, 0)); t.Add(new(0, 0, 0x400, 120));
    byte[] packet = Snapshot(t);
    Check(r.Apply(packet) && r.Apply(packet));
    Check(output.Edges.Count == 3 && output.X == 1 && output.Y == 2);
}
static void Reorder()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(5, 0, 1, 0)); var older = Snapshot(t);
    t.Add(new(10, 0, 2, 0)); var newer = Snapshot(t);
    ulong latest = 0;
    Accept(2, newer); Accept(1, older); Accept(2, newer);
    Check(output.X == 15 && output.Edges.Count == 2);
    void Accept(ulong seq, byte[] data) { if (seq <= latest) return; Check(r.Apply(data)); latest = seq; }
}
static void AckHistory()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(5, 0, 1, 0)); Check(r.Apply(Snapshot(t))); t.Acknowledge(r.LastEdge);
    Check(t.Edges.Count == 0);
    t.Add(new(5, 0, 2, 0)); Check(r.Apply(Snapshot(t)) && r.LastEdge == 2 && output.X == 10);
    t.Acknowledge(2); Check(r.Apply(Snapshot(t)) && output.Edges.Count == 2);
}
static void RejectGap()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(1, 0, 1, 0)); t.Acknowledge(1); t.Add(new(3, 0, 2, 0));
    Check(!r.Apply(Snapshot(t)) && output.Edges.Count == 0 && output.X == 0);
}
static void RejectFlags()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(1, 0, 0x8000, 0));
    Check(!r.Apply(Snapshot(t)) && output.X == 0);
}
static void Authentication()
{
    byte[] key = RandomNumberGenerator.GetBytes(32), other = RandomNumberGenerator.GetBytes(32);
    byte[] buffer = new byte[Protocol.MaxPacket];
    var h = new PacketHeader(PacketKind.Data, 123, 456, 7);
    byte[] payload = [1, 2, 3];
    int length = Protocol.Write(buffer, key, h, payload);
    var data = buffer.AsSpan(0, length);
    Check(Protocol.TryRead(data, key, out var decoded, out int size) && h == decoded && size == 3);
    Check(!Protocol.TryRead(data, other, out _, out _));
    data[Protocol.HeaderSize] ^= 0x80;
    Check(!Protocol.TryRead(data, key, out _, out _));
    data[Protocol.HeaderSize] ^= 0x80;
    Check(!Protocol.TryRead(data[..^1], key, out _, out _));
}
static void HistoryLimit()
{
    var t = new MouseTimeline();
    for (int i = 0; i < Protocol.MaxEdges; ++i) Check(t.Add(new(0, 0, (ushort)(i % 2 == 0 ? 1 : 2), 0)));
    Check(!t.Add(new(0, 0, 1, 0)));
    var packet = Snapshot(t);
    Check(Protocol.HeaderSize + packet.Length + Protocol.TagSize == Protocol.MaxPacket && Protocol.MaxPacket < 1200);
}
static void WheelAndXButtons()
{
    var t = new MouseTimeline(); var output = new FakeOutput(); var r = new MouseReplay(output);
    t.Add(new(0, 0, 0x0040, 0)); t.Add(new(0, 0, 0x0080, 0));
    t.Add(new(0, 0, 0x0400, -120)); t.Add(new(0, 0, 0x0800, 120));
    Check(r.Apply(Snapshot(t)));
    Check(output.Edges.Count == 4 && output.Edges[2].Item4 == -120 && output.Edges[3].Item3 == 0x0800);
}
static void AuthenticatePause()
{
    byte[] key = RandomNumberGenerator.GetBytes(32);
    byte[] buffer = new byte[Protocol.MaxPacket];
    foreach (ulong sequence in new ulong[] { 0, 17 })
    {
        var header = new PacketHeader(PacketKind.Paused, 123, 456, sequence);
        int length = Protocol.Write(buffer, key, header, ReadOnlySpan<byte>.Empty);
        Check(Protocol.TryRead(buffer.AsSpan(0, length), key, out var decoded, out int size) && decoded == header && size == 0);
        buffer[4] = (byte)PacketKind.Ack;
        Check(!Protocol.TryRead(buffer.AsSpan(0, length), key, out _, out _));
    }
}
static void StickyPause()
{
    var gate = new InputPauseGate();
    Check(!gate.Observe(true));
    Check(gate.Observe(false));
    Check(gate.Observe(true));
    Check(!new InputPauseGate().Observe(true));
}
static void FreshSession()
{
    var old = new MouseTimeline();
    var output = new FakeOutput();
    var replay = new MouseReplay(output);
    var gate = new InputPauseGate();
    old.Add(new(5, 0, 1, 0));
    Check(!gate.Observe(true) && replay.Apply(Snapshot(old)));
    gate.Observe(false);
    old.Add(new(90, 0, 2, 0));
    old.Add(new(100, 0, 1, 0));
    // Even after the desktop is available, a delayed packet from the paused session must not replay.
    if (!gate.Observe(true)) replay.Apply(Snapshot(old));
    Check(output.X == 5 && output.Edges.Count == 1);
    output.ReleaseAll();
    Check(output.Releases == 1);
    // A fresh handshake creates an empty timeline and replay state.
    var fresh = new MouseTimeline();
    replay = new MouseReplay(output);
    gate = new InputPauseGate();
    fresh.Add(new(3, -2, 0, 0));
    Check(!gate.Observe(true) && replay.Apply(Snapshot(fresh)));
    Check(output.X == 8 && output.Y == -2 && output.Edges.Count == 1 && replay.LastEdge == 0);
}
static byte[] Snapshot(MouseTimeline timeline)
{
    var buffer = new byte[Protocol.DataHeaderSize + Protocol.MaxEdges * Protocol.EdgeSize];
    int length = Protocol.WriteData(buffer, timeline.X, timeline.Y, timeline.LastEdge, timeline.Edges);
    return buffer[..length];
}
static void Check(bool condition) { if (!condition) throw new InvalidOperationException("Assertion failed"); }

sealed class FakeOutput : IMouseOutput
{
    public int X, Y, Releases;
    public List<(int, int, ushort, short)> Edges { get; } = [];
    public void Move(int x, int y) { X += x; Y += y; }
    public void Apply(ushort flags, short wheel) => Edges.Add((X, Y, flags, wheel));
    public void ReleaseAll() => ++Releases;
}
