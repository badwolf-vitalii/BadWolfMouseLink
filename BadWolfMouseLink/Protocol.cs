using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BadWolfMouseLink;

internal readonly record struct MouseSample(int X, int Y, ushort Flags, short Wheel);
internal readonly record struct MouseEdge(ulong Id, long X, long Y, ushort Flags, short Wheel);
internal enum PacketKind : byte { Hello = 1, Challenge, Start, Ack, Data, Stop, Paused }
internal readonly record struct PacketHeader(PacketKind Kind, ulong Session, ulong Challenge, ulong Sequence);

// Every datagram is authenticated. A fresh receiver challenge binds packets to this session.
// The payload is not encrypted. Do not expose this listener to the public Internet.
internal static class Protocol
{
    public const int Port = 47777;
    public const int HeartbeatMs = 50;
    public const int SenderTimeoutMs = 600;
    public const int ReceiverTimeoutMs = 750;
    public const int MaxEdges = 32;
    public const int HeaderSize = 32;
    public const int TagSize = 16;
    public const int DataHeaderSize = 28;
    public const int EdgeSize = 28;
    public const int MaxPacket = HeaderSize + DataHeaderSize + MaxEdges * EdgeSize + TagSize;
    public const ushort KnownFlags = 0x0FFF;
    private const uint Magic = 0x324C4D42;

    public static ulong NewNonce()
    {
        Span<byte> bytes = stackalloc byte[8];
        ulong result;
        do { RandomNumberGenerator.Fill(bytes); result = BinaryPrimitives.ReadUInt64LittleEndian(bytes); }
        while (result == 0);
        return result;
    }

    public static int Write(Span<byte> buffer, byte[] key, PacketHeader header, ReadOnlySpan<byte> payload)
    {
        int body = HeaderSize + payload.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, Magic);
        buffer[4] = (byte)header.Kind;
        buffer.Slice(5, 3).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[8..], header.Session);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[16..], header.Challenge);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[24..], header.Sequence);
        payload.CopyTo(buffer[HeaderSize..]);
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(key, buffer[..body], hash);
        hash[..TagSize].CopyTo(buffer[body..]);
        return body + TagSize;
    }

    public static bool TryRead(ReadOnlySpan<byte> buffer, byte[] key, out PacketHeader header, out int payloadLength)
    {
        header = default;
        payloadLength = 0;
        if (buffer.Length < HeaderSize + TagSize || buffer.Length > MaxPacket ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer) != Magic ||
            buffer[4] < 1 || buffer[4] > (byte)PacketKind.Paused || buffer[5] != 0 || buffer[6] != 0 || buffer[7] != 0)
            return false;
        int body = buffer.Length - TagSize;
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(key, buffer[..body], hash);
        if (!CryptographicOperations.FixedTimeEquals(hash[..TagSize], buffer[body..])) return false;
        header = new PacketHeader((PacketKind)buffer[4],
            BinaryPrimitives.ReadUInt64LittleEndian(buffer[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buffer[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buffer[24..]));
        payloadLength = body - HeaderSize;
        return header.Session != 0;
    }

    public static int WriteData(Span<byte> buffer, long x, long y, ulong lastEdge, List<MouseEdge> edges)
    {
        BinaryPrimitives.WriteInt64LittleEndian(buffer, x);
        BinaryPrimitives.WriteInt64LittleEndian(buffer[8..], y);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[16..], lastEdge);
        BinaryPrimitives.WriteInt32LittleEndian(buffer[24..], edges.Count);
        int offset = DataHeaderSize;
        foreach (var e in edges)
        {
            var row = buffer[offset..];
            BinaryPrimitives.WriteUInt64LittleEndian(row, e.Id);
            BinaryPrimitives.WriteInt64LittleEndian(row[8..], e.X);
            BinaryPrimitives.WriteInt64LittleEndian(row[16..], e.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(row[24..], e.Flags);
            BinaryPrimitives.WriteInt16LittleEndian(row[26..], e.Wheel);
            offset += EdgeSize;
        }
        return offset;
    }

    public static MouseEdge ReadEdge(ReadOnlySpan<byte> row) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(row), BinaryPrimitives.ReadInt64LittleEndian(row[8..]),
        BinaryPrimitives.ReadInt64LittleEndian(row[16..]), BinaryPrimitives.ReadUInt16LittleEndian(row[24..]),
        BinaryPrimitives.ReadInt16LittleEndian(row[26..]));
}

// Cumulative motion and unacknowledged discrete events are retransmitted in each snapshot.
// A suspended session is never allowed to replay input again. Only a fresh
// authenticated handshake can create a new gate and a new movement timeline.
internal sealed class InputPauseGate
{
    public bool Paused { get; private set; }
    public bool Observe(bool desktopAvailable)
    {
        if (!desktopAvailable) Paused = true;
        return Paused;
    }
}

internal sealed class MouseTimeline
{
    public long X { get; private set; }
    public long Y { get; private set; }
    public ulong LastEdge { get; private set; }
    public List<MouseEdge> Edges { get; } = new(Protocol.MaxEdges);

    public bool Add(MouseSample sample)
    {
        X += sample.X;
        Y += sample.Y;
        if (sample.Flags == 0) return true;
        if (Edges.Count == Protocol.MaxEdges) return false;
        Edges.Add(new MouseEdge(++LastEdge, X, Y, sample.Flags, sample.Wheel));
        return true;
    }

    public void Acknowledge(ulong id)
    {
        int n = 0;
        while (n < Edges.Count && Edges[n].Id <= id) ++n;
        if (n > 0) Edges.RemoveRange(0, n);
    }
}

// Separate from the Windows injection layer, so the packet/recovery logic can be tested on any OS.
internal interface IMouseOutput
{
    void Move(int x, int y);
    void Apply(ushort flags, short wheel);
    void ReleaseAll();
}

internal sealed class MouseReplay(IMouseOutput output)
{
    private long _x, _y;
    public ulong LastEdge { get; private set; }

    public bool Apply(ReadOnlySpan<byte> data)
    {
        if (data.Length < Protocol.DataHeaderSize) return false;
        long x = BinaryPrimitives.ReadInt64LittleEndian(data);
        long y = BinaryPrimitives.ReadInt64LittleEndian(data[8..]);
        ulong last = BinaryPrimitives.ReadUInt64LittleEndian(data[16..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(data[24..]);
        if (count < 0 || count > Protocol.MaxEdges || data.Length != Protocol.DataHeaderSize + count * Protocol.EdgeSize ||
            last < LastEdge || last - LastEdge > Protocol.MaxEdges || (ulong)count > last)
            return false;
        // Validate the full contiguous edge range before injecting anything.
        ulong previous = last - (ulong)count;
        if (previous > LastEdge) return false;
        for (int i = 0; i < count; ++i)
        {
            var e = Protocol.ReadEdge(data[(Protocol.DataHeaderSize + i * Protocol.EdgeSize)..]);
            if (e.Id != ++previous || e.Flags == 0 || (e.Flags & ~Protocol.KnownFlags) != 0) return false;
        }
        for (int i = 0; i < count; ++i)
        {
            var e = Protocol.ReadEdge(data[(Protocol.DataHeaderSize + i * Protocol.EdgeSize)..]);
            if (e.Id <= LastEdge) continue;
            MoveTo(e.X, e.Y);
            output.Apply(e.Flags, e.Wheel);
            LastEdge = e.Id;
        }
        MoveTo(x, y);
        return LastEdge == last;
    }

    private void MoveTo(long x, long y)
    {
        int dx = checked((int)checked(x - _x));
        int dy = checked((int)checked(y - _y));
        if (dx != 0 || dy != 0) output.Move(dx, dy);
        _x = x;
        _y = y;
    }
}
