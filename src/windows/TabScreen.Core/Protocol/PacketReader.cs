using System.Buffers.Binary;
using System.Net.Sockets;

namespace TabScreen.Core.Protocol;

/// <summary>A fully read protocol packet: header plus payload.</summary>
public sealed class Packet
{
    public Packet(MessageType type, byte flags, byte[] payload)
    {
        Type = type;
        Flags = flags;
        Payload = payload;
    }

    public MessageType Type { get; }
    public byte Flags { get; }
    public byte[] Payload { get; }
}

/// <summary>Parsed client input event.</summary>
public readonly record struct InputEvent(
    InputKind Kind,
    PointerButton Button,
    int X,
    int Y,
    int Wheel,
    uint KeyCode,
    uint Modifiers,
    uint PointerId);

/// <summary>Parsed client hello.</summary>
public readonly record struct ClientHello(
    byte ProtocolMajor,
    byte ProtocolMinor,
    string DeviceName,
    int DeviceWidth,
    int DeviceHeight,
    byte Capabilities);

/// <summary>
/// Reads length-prefixed packets from a stream. Tolerates partial reads and
/// rejects oversized payloads so a malicious or buggy peer cannot force a huge
/// allocation.
/// </summary>
public sealed class PacketReader
{
    private readonly Stream _stream;
    private readonly int _maxPayload;
    private readonly byte[] _header = new byte[Wire.HeaderSize];

    public PacketReader(Stream stream, int maxPayloadBytes = 32 * 1024 * 1024)
    {
        _stream = stream;
        _maxPayload = maxPayloadBytes;
    }

    /// <summary>Reads the next packet, or returns null on clean EOF.</summary>
    public async Task<Packet?> ReadAsync(CancellationToken cancellationToken)
    {
        int headerRead = await ReadExactAsync(_header, 0, Wire.HeaderSize, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0) return null;
        if (headerRead < Wire.HeaderSize) throw new IOException("Connection closed mid-header.");

        var type = (MessageType)_header[0];
        byte flags = _header[1];
        int length = BinaryPrimitives.ReadInt32LittleEndian(_header.AsSpan(2, 4));
        if (length < 0 || length > _maxPayload)
        {
            throw new IOException($"Declared payload length {length} exceeds limit {_maxPayload}.");
        }

        var payload = length == 0 ? Array.Empty<byte>() : new byte[length];
        if (length > 0)
        {
            int read = await ReadExactAsync(payload, 0, length, cancellationToken).ConfigureAwait(false);
            if (read < length) throw new IOException("Connection closed mid-payload.");
        }

        return new Packet(type, flags, payload);
    }

    private async Task<int> ReadExactAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < count)
        {
            int read = await _stream.ReadAsync(buffer.AsMemory(offset + total, count - total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}

/// <summary>Parsers for inbound payload types. Each validates lengths and throws
/// <see cref="ProtocolException"/> on malformed input rather than crashing.</summary>
public static class PacketParser
{
    public static ClientHello ParseHello(Packet packet)
    {
        var span = packet.Payload.AsSpan();
        int offset = 0;
        byte major = ReadByte(span, ref offset);
        byte minor = ReadByte(span, ref offset);
        ushort nameLen = ReadUInt16(span, ref offset);
        EnsureRemaining(span, offset, nameLen);
        string name = System.Text.Encoding.UTF8.GetString(span.Slice(offset, nameLen));
        offset += nameLen;
        uint w = ReadUInt32(span, ref offset);
        uint h = ReadUInt32(span, ref offset);
        byte caps = ReadByte(span, ref offset);
        return new ClientHello(major, minor, name, (int)w, (int)h, caps);
    }

    public static InputEvent ParseInput(Packet packet)
    {
        var span = packet.Payload.AsSpan();
        // kind(1) + button(1) + reserved(2) + x(4) + y(4) + wheel(4) +
        // keyCode(4) + modifiers(4) + pointerId(4) = 28 bytes.
        if (span.Length < 28) throw new ProtocolException("Input event too short.");
        int offset = 0;
        var kind = (InputKind)ReadByte(span, ref offset);
        var button = (PointerButton)ReadByte(span, ref offset);
        _ = ReadUInt16(span, ref offset); // reserved
        uint x = ReadUInt32(span, ref offset);
        uint y = ReadUInt32(span, ref offset);
        int wheel = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(offset, 4)); offset += 4;
        uint key = ReadUInt32(span, ref offset);
        uint mods = ReadUInt32(span, ref offset);
        uint pointerId = ReadUInt32(span, ref offset);
        return new InputEvent(kind, button, (int)x, (int)y, wheel, key, mods, pointerId);
    }

    public static long ParseTimestamp(Packet packet)
    {
        if (packet.Payload.Length < 8) throw new ProtocolException("Timestamp payload too short.");
        return BinaryPrimitives.ReadInt64LittleEndian(packet.Payload.AsSpan(0, 8));
    }

    private static void EnsureRemaining(ReadOnlySpan<byte> span, int offset, int count)
    {
        if (offset + count > span.Length) throw new ProtocolException("Truncated payload.");
    }

    private static byte ReadByte(ReadOnlySpan<byte> span, ref int offset)
    {
        EnsureRemaining(span, offset, 1);
        return span[offset++];
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> span, ref int offset)
    {
        EnsureRemaining(span, offset, 2);
        var v = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(offset, 2));
        offset += 2;
        return v;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> span, ref int offset)
    {
        EnsureRemaining(span, offset, 4);
        var v = BinaryPrimitives.ReadUInt32LittleEndian(span.Slice(offset, 4));
        offset += 4;
        return v;
    }
}

public sealed class ProtocolException : Exception
{
    public ProtocolException(string message) : base(message) { }
}
