using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace BadWolfMouseLink;

internal static class NetworkTime
{
    public static long Now => Stopwatch.GetTimestamp();
    public static double Age(long timestamp) => Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds;
    public static bool IsTransient(SocketException e) => e.SocketErrorCode is SocketError.WouldBlock or SocketError.NoBufferSpaceAvailable;
}

internal sealed class SenderSession(IPAddress address, int port, byte[] key)
{
    private readonly record struct QueuedSample(MouseSample Sample, long CapturedAt);
    private readonly ConcurrentQueue<QueuedSample> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _inputGate = new();
    private int _queued, _stop;
    private volatile bool _active, _finished;
    private volatile string _status = "Connecting...";
    private long _lastAck;
    private int _rttTenths = -1, _inputSendMicros = -1;
    private Thread? _thread;

    public bool Finished => _finished;
    public bool Running => !_finished && Volatile.Read(ref _stop) == 0;
    public bool IsForwarding => _active && Running && NetworkTime.Age(Interlocked.Read(ref _lastAck)) <= Protocol.SenderTimeoutMs;
    public string Status => _status;
    public string Rtt => Volatile.Read(ref _rttTenths) < 0 ? "--" : $"{Volatile.Read(ref _rttTenths) / 10.0:F1} ms";

    public string InputToSend
    {
        get
        {
            int micros = Volatile.Read(ref _inputSendMicros);
            return micros < 0 ? "--" : $"{micros / 1000.0:F3} ms";
        }
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "MouseLink UDP sender", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public void Stop(string reason = "Local control restored.")
    {
        if (Interlocked.Exchange(ref _stop, 1) == 0) _status = reason;
        _wake.Set();
    }

    public void Join() => _thread?.Join(1500);

    public void Enqueue(MouseSample sample)
    {
        long capturedAt = NetworkTime.Now;
        lock (_inputGate)
        {
            if (!IsForwarding) return;
            if (Interlocked.Increment(ref _queued) > 4096)
            {
                Interlocked.Decrement(ref _queued);
                Stop("Input queue overloaded. Local control restored.");
                return;
            }
            _queue.Enqueue(new QueuedSample(sample, capturedAt));
        }
        _wake.Set();
    }

    private void Run()
    {
        try
        {
            var desktop = new DesktopAvailability();
            bool resuming = false;
            while (Running)
            {
                while (Running && (!desktop.IsAvailable || (resuming && NativeMouse.AnyButtonDown())))
                {
                    _status = "Paused: waiting for the local desktop and released mouse buttons.";
                    resuming = true;
                    _wake.WaitOne(25);
                }
                if (!Running || !RunConnection(desktop, resuming)) break;
                resuming = true;
                _wake.WaitOne(25);
            }
        }
        catch (Exception ex) { Stop($"Sender error: {ex.Message}. Local control restored."); }
        finally { _active = false; _finished = true; }
    }

    // Return true only for an explicitly suspended desktop, not for a lost network.
    private bool RunConnection(DesktopAvailability desktop, bool resuming)
    {
        ulong session = Protocol.NewNonce(), challenge = 0, sequence = 0, lastAckSequence = 0;
        var tx = new byte[Protocol.MaxPacket];
        var rx = new byte[Protocol.MaxPacket + 1];
        var payload = new byte[Protocol.DataHeaderSize + Protocol.MaxEdges * Protocol.EdgeSize];
        var timeline = new MouseTimeline();
        var sentSequences = new ulong[512];
        var sentTimes = new long[512];
        Socket? socket = null;
        SocketReadSignal? readSignal = null;
        long lastSent = 0;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                Blocking = false,
                SendBufferSize = 64 * 1024,
                ReceiveBufferSize = 64 * 1024
            };
            socket.Connect(new IPEndPoint(address, port));
            readSignal = new SocketReadSignal(socket);
            WaitHandle[] signals = [_wake, readSignal.Signal];
            long started = NetworkTime.Now;
            _status = resuming ? "Resuming remote control..." : "Connecting...";
            bool connected = false;
            while (Running && NetworkTime.Age(started) < 3000)
            {
                if (!desktop.IsAvailable) return true;
                if (lastSent == 0 || NetworkTime.Age(lastSent) >= 100)
                {
                    SendPacket(challenge == 0 ? PacketKind.Hello : PacketKind.Start, 0, ReadOnlySpan<byte>.Empty);
                    lastSent = NetworkTime.Now;
                }
                if (readSignal.Signal.WaitOne(0))
                {
                    readSignal.ResetBeforeRead();
                    while (socket.Poll(0, SelectMode.SelectRead))
                    {
                        int received = Receive(socket, rx);
                        if (received <= 0) break;
                        if (!Protocol.TryRead(rx.AsSpan(0, received), key, out var h, out int size) || h.Session != session) continue;
                        if (h.Kind == PacketKind.Challenge && h.Challenge != 0 && h.Sequence == 0 && size == 0)
                        {
                            challenge = h.Challenge;
                            SendPacket(PacketKind.Start, 0, ReadOnlySpan<byte>.Empty);
                            lastSent = NetworkTime.Now;
                        }
                        else if (h.Kind == PacketKind.Paused && challenge != 0 && h.Challenge == challenge && h.Sequence == 0 && size == 0)
                        {
                            // An authenticated peer is still alive, but cannot accept input.
                            started = NetworkTime.Now;
                            resuming = true;
                            _status = "Paused: waiting for the receiver desktop to become available.";
                        }
                        else if (h.Kind == PacketKind.Ack && challenge != 0 && h.Challenge == challenge && h.Sequence == 0 && size == 8 &&
                            BinaryPrimitives.ReadUInt64LittleEndian(rx.AsSpan(Protocol.HeaderSize)) == 0)
                        {
                            connected = true;
                            break;
                        }
                    }
                }
                if (connected) break;
                WaitHandle.WaitAny(signals, 10);
            }
            if (!Running) return false;
            if (!connected) { Stop("No authenticated receiver response. Check IP, port, key and firewall."); return false; }
            if (!desktop.CheckNow()) return true;
            if (NativeMouse.AnyButtonDown())
            {
                if (resuming) return true;
                Stop("Release all mouse buttons and switch again."); return false;
            }
            Interlocked.Exchange(ref _lastAck, NetworkTime.Now);
            Volatile.Write(ref _rttTenths, -1);
            Volatile.Write(ref _inputSendMicros, -1);
            lock (_inputGate) _active = true;
            _status = "Remote control active. Ctrl+Alt+F10 returns to local.";
            SendSnapshot();

            while (Running)
            {
                if (!desktop.IsAvailable)
                {
                    _status = "Paused: local input desktop unavailable.";
                    return true;
                }
                // Reset the network notification atomically before draining ACKs.
                // The socket and the raw input queue can both wake this worker.
                if (readSignal.Signal.WaitOne(0))
                {
                    readSignal.ResetBeforeRead();
                    for (int i = 0; i < 64 && socket.Poll(0, SelectMode.SelectRead); ++i)
                    {
                        int n = Receive(socket, rx);
                        if (n <= 0) break;
                        if (!Protocol.TryRead(rx.AsSpan(0, n), key, out var h, out int size) ||
                            h.Session != session || h.Challenge != challenge ||
                            h.Sequence <= lastAckSequence || h.Sequence > sequence) continue;
                        if (h.Kind == PacketKind.Paused && size == 0)
                        {
                            _status = "Paused: receiver input desktop unavailable.";
                            return true;
                        }
                        if (h.Kind != PacketKind.Ack || size != 8) continue;
                        ulong acknowledged = BinaryPrimitives.ReadUInt64LittleEndian(rx.AsSpan(Protocol.HeaderSize));
                        if (acknowledged > timeline.LastEdge) continue;
                        lastAckSequence = h.Sequence;
                        Interlocked.Exchange(ref _lastAck, NetworkTime.Now);
                        timeline.Acknowledge(acknowledged);
                        int slot = (int)(h.Sequence % (ulong)sentSequences.Length);
                        if (sentSequences[slot] == h.Sequence)
                            Volatile.Write(ref _rttTenths, (int)(NetworkTime.Age(sentTimes[slot]) * 10));
                    }
                }
                if (NetworkTime.Age(Interlocked.Read(ref _lastAck)) > Protocol.SenderTimeoutMs)
                {
                    Stop("Receiver connection lost. Local control restored."); break;
                }
                bool hadInput = false;
                for (int i = 0; i < 32 && Running && _queue.TryDequeue(out var sample); ++i)
                {
                    Interlocked.Decrement(ref _queued);
                    hadInput = true;
                    if (!timeline.Add(sample.Sample)) { Stop("Too many unacknowledged mouse events. Local control restored."); break; }
                    if (SendSnapshot())
                        Volatile.Write(ref _inputSendMicros, (int)Math.Min(int.MaxValue, NetworkTime.Age(sample.CapturedAt) * 1000));
                }
                if (!Running) break;
                if (NetworkTime.Age(lastSent) >= Protocol.HeartbeatMs) SendSnapshot();
                // The timeout is only for periodic desktop/watchdog/heartbeat checks.
                // Neither incoming ACKs nor new input must wait for it to expire.
                if (!hadInput) WaitHandle.WaitAny(signals, 10);
            }
        }
        catch (Exception ex) { Stop($"Network error: {ex.Message}. Local control restored."); }
        finally
        {
            lock (_inputGate)
            {
                _active = false;
                _queue.Clear();
                Interlocked.Exchange(ref _queued, 0);
            }
            if (socket is not null && challenge != 0)
            {
                // Best-effort fast release; the receiver watchdog is the backup.
                try { for (int i = 0; i < 3; ++i) SendPacket(PacketKind.Stop, ++sequence, ReadOnlySpan<byte>.Empty); } catch { }
            }
            // Closing the socket removes its Winsock event registration.
            // Do not close the event handle while Winsock may still signal it.
            try { socket?.Dispose(); }
            finally { readSignal?.Dispose(); }
        }
        return false;

        bool SendSnapshot()
        {
            int length = Protocol.WriteData(payload, timeline.X, timeline.Y, timeline.LastEdge, timeline.Edges);
            ++sequence;
            int slot = (int)(sequence % (ulong)sentSequences.Length);
            sentSequences[slot] = sequence;
            sentTimes[slot] = NetworkTime.Now;
            bool sent = SendPacket(PacketKind.Data, sequence, payload.AsSpan(0, length));
            lastSent = NetworkTime.Now;
            return sent;
        }

        bool SendPacket(PacketKind kind, ulong seq, ReadOnlySpan<byte> data)
        {
            int length = Protocol.Write(tx, key, new PacketHeader(kind, session, challenge, seq), data);
            try { return socket!.Send(tx.AsSpan(0, length), SocketFlags.None) == length; }
            catch (SocketException ex) when (NetworkTime.IsTransient(ex)) { return false; /* The next snapshot repairs a drop. */ }
        }
    }

    private static int Receive(Socket socket, byte[] buffer)
    {
        try { return socket.Receive(buffer, SocketFlags.None); }
        catch (SocketException ex) when (NetworkTime.IsTransient(ex) || ex.SocketErrorCode == SocketError.MessageSize) { return 0; }
    }
}

internal sealed class ReceiverSession(IPAddress bindAddress, int port, byte[] key)
{
    private volatile bool _stop, _finished;
    private volatile string _status = "Starting listener...";
    private Thread? _thread;
    public bool Finished => _finished;
    public bool Running => !_finished && !_stop;
    public string Status => _status;

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "MouseLink UDP receiver", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }
    public void Stop() => _stop = true;
    public void Join() => _thread?.Join(1500);

    private void Run()
    {
        Socket? socket = null;
        var injector = new NativeMouse();
        var desktop = new DesktopAvailability();
        var gate = new InputPauseGate();
        MouseReplay? replay = null;
        ulong session = 0, challenge = 0, lastSequence = 0;
        ulong pendingSession = 0, pendingChallenge = 0;
        IPEndPoint? peer = null, pendingPeer = null;
        long pendingAt = 0, lastData = 0, lastAck = 0;
        var rx = new byte[Protocol.MaxPacket + 1];
        var tx = new byte[Protocol.MaxPacket];
        var ackPayload = new byte[8];
        EndPoint source = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
            {
                Blocking = false, ExclusiveAddressUse = true,
                ReceiveBufferSize = 128 * 1024, SendBufferSize = 64 * 1024
            };
            socket.Bind(new IPEndPoint(bindAddress, port));
            _status = $"Listening on {bindAddress}:{port}. Waiting for sender.";
            while (!_stop)
            {
                bool desktopAvailable = desktop.IsAvailable;
                if (peer is not null && gate.Observe(desktopAvailable))
                    _status = "Paused: input desktop unavailable. Waiting for a fresh handshake.";
                if (peer is not null && NetworkTime.Age(lastData) > Protocol.ReceiverTimeoutMs)
                    EndSession("Sender timed out. Waiting for sender.");
                if (peer is null && pendingPeer is not null && NetworkTime.Age(pendingAt) > 3000)
                {
                    pendingPeer = null;
                    _status = "Waiting for sender.";
                }
                if ((peer is null || gate.Paused) && desktopAvailable && injector.HasHeldButtons)
                {
                    // Retry a failed release (for example after leaving a secure desktop).
                    try { injector.ReleaseAll(); } catch { }
                }
                if (!socket.Poll(10000, SelectMode.SelectRead)) continue;
                int n;
                try { n = socket.ReceiveFrom(rx, ref source); }
                catch (SocketException ex) when (NetworkTime.IsTransient(ex) || ex.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset) { continue; }
                if (source is not IPEndPoint remote || !Protocol.TryRead(rx.AsSpan(0, n), key, out var h, out int size)) continue;
                if (h.Kind == PacketKind.Hello && h.Challenge == 0 && h.Sequence == 0 && size == 0 && peer is null)
                {
                    if (pendingPeer is null || !pendingPeer.Equals(remote) || pendingSession != h.Session || NetworkTime.Age(pendingAt) > 3000)
                    {
                        pendingPeer = remote; pendingSession = h.Session; pendingChallenge = Protocol.NewNonce(); pendingAt = NetworkTime.Now;
                    }
                    Send(remote, PacketKind.Challenge, h.Session, pendingChallenge, 0, ReadOnlySpan<byte>.Empty);
                    continue;
                }
                if (h.Kind == PacketKind.Start && h.Sequence == 0 && size == 0)
                {
                    if (peer is null && pendingPeer is not null && pendingPeer.Equals(remote) && h.Session == pendingSession &&
                        h.Challenge == pendingChallenge && NetworkTime.Age(pendingAt) <= 3000)
                    {
                        if (!desktop.CheckNow() || injector.HasHeldButtons)
                        {
                            // Refresh the pending challenge only for authenticated Start packets.
                            pendingAt = NetworkTime.Now;
                            _status = "Paused: waiting for the input desktop or button release.";
                            Send(remote, PacketKind.Paused, h.Session, h.Challenge, 0, ReadOnlySpan<byte>.Empty);
                            continue;
                        }
                        peer = remote; session = h.Session; challenge = h.Challenge;
                        gate = new InputPauseGate();
                        lastSequence = 0; lastData = NetworkTime.Now; lastAck = 0;
                        replay = new MouseReplay(injector); pendingPeer = null;
                        _status = $"Connected: {remote.Address}. Receiving mouse input.";
                    }
                    if (peer is not null && peer.Equals(remote) && session == h.Session && challenge == h.Challenge && lastSequence == 0)
                    {
                        if (gate.Paused) Send(remote, PacketKind.Paused, session, challenge, 0, ReadOnlySpan<byte>.Empty);
                        else SendAck(0);
                    }
                    continue;
                }
                if (peer is null && pendingPeer is not null && pendingPeer.Equals(remote) &&
                    h.Session == pendingSession && h.Challenge == pendingChallenge && h.Kind == PacketKind.Stop && h.Sequence > 0 && size == 0)
                {
                    pendingPeer = null;
                    _status = "Sender switched to local. Waiting for sender.";
                    continue;
                }
                if (peer is null || !peer.Equals(remote) || h.Session != session || h.Challenge != challenge || h.Sequence <= lastSequence) continue;
                if (h.Kind == PacketKind.Stop && size == 0)
                {
                    EndSession("Sender switched to local. Waiting for sender."); continue;
                }
                if (h.Kind != PacketKind.Data) continue;
                if (gate.Observe(desktop.IsAvailable))
                {
                    PauseData(h.Sequence);
                    continue;
                }
                try
                {
                    ulong previousEdge = replay!.LastEdge;
                    if (!replay.Apply(rx.AsSpan(Protocol.HeaderSize, size)))
                    {
                        EndSession("Invalid event history. Buttons released. Waiting for sender."); continue;
                    }
                    lastSequence = h.Sequence;
                    lastData = NetworkTime.Now;
                    if (lastAck == 0 || NetworkTime.Age(lastAck) >= Protocol.HeartbeatMs || replay.LastEdge != previousEdge)
                        SendAck(lastSequence);
                }
                catch (Win32Exception) when (!desktop.CheckNow())
                {
                    // The desktop can switch between the last check and SendInput.
                    gate.Observe(false);
                    PauseData(h.Sequence);
                }
                catch (Exception ex) { EndSession($"Input error: {ex.Message}. Waiting for sender."); }
            }
        }
        catch (Exception ex) { _status = $"Receiver error: {ex.Message}"; }
        finally
        {
            try { if (desktop.CheckNow()) injector.ReleaseAll(); } catch { }
            socket?.Dispose();
            _finished = true;
        }

        void Send(IPEndPoint target, PacketKind kind, ulong sid, ulong nonce, ulong seq, ReadOnlySpan<byte> data)
        {
            int length = Protocol.Write(tx, key, new PacketHeader(kind, sid, nonce, seq), data);
            try { socket!.SendTo(tx.AsSpan(0, length), SocketFlags.None, target); }
            catch (SocketException ex) when (NetworkTime.IsTransient(ex) || ex.SocketErrorCode == SocketError.ConnectionReset) { }
        }
        void SendAck(ulong seq)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(ackPayload, replay!.LastEdge);
            Send(peer!, PacketKind.Ack, session, challenge, seq, ackPayload);
            lastAck = NetworkTime.Now;
        }
        void PauseData(ulong seq)
        {
            lastSequence = seq;
            lastData = NetworkTime.Now;
            _status = "Paused: input desktop unavailable. Waiting for a fresh handshake.";
            Send(peer!, PacketKind.Paused, session, challenge, seq, ReadOnlySpan<byte>.Empty);
        }
        void EndSession(string message)
        {
            try { if (desktop.CheckNow()) injector.ReleaseAll(); } catch (Exception ex) { message += $" Release error: {ex.Message}"; }
            peer = null; replay = null; pendingPeer = null; _status = message;
        }
    }
}
