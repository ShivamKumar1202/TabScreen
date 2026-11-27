using System.Buffers.Binary;

namespace TabScreen.Core.Protocol;

/// <summary>Serializes protocol messages into byte arrays ready for the transport.</summary>
public static class PacketWriter
{
    public static byte[] Frame(byte[] jpeg, bool keyframe = false)
    {
        var packet = new byte[Wire.HeaderSize + jpeg.Length];
        packet[0] = (byte)MessageType.Frame;
        packet[1] = Wire.FlagJpeg;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2, 4), jpeg.Length);
        jpeg.CopyTo(packet.AsSpan(Wire.HeaderSize));
        return packet;
    }

    public static byte[] HelloAck(string hostName, int width, int height, int targetFps, string encoderName)
    {
        var payload = new PayloadBuilder();
        payload.WriteByte(Wire.ProtocolMajor);
        payload.WriteByte(Wire.ProtocolMinor);

        var nameBytes = System.Text.Encoding.UTF8.GetBytes(hostName ?? string.Empty);
        payload.WriteUInt16((ushort)Math.Min(nameBytes.Length, ushort.MaxValue));
        payload.WriteBytes(nameBytes);

        payload.WriteUInt32((uint)width);
        payload.WriteUInt32((uint)height);
        payload.WriteUInt32((uint)targetFps);

        var encBytes = System.Text.Encoding.UTF8.GetBytes(encoderName ?? string.Empty);
        payload.WriteUInt16((ushort)Math.Min(encBytes.Length, ushort.MaxValue));
        payload.WriteBytes(encBytes);

        return BuildPacket(MessageType.HelloAck, 0, payload.ToArray());
    }

    public static byte[] Status(SessionState state, string message, int fps, int kbps, int dropped, int rttMs)
    {
        var payload = new PayloadBuilder();
        payload.WriteByte((byte)state);
        var msg = System.Text.Encoding.UTF8.GetBytes(message ?? string.Empty);
        payload.WriteUInt16((ushort)Math.Min(msg.Length, ushort.MaxValue));
        payload.WriteBytes(msg);
        payload.WriteUInt32((uint)Math.Max(0, fps));
        payload.WriteUInt32((uint)Math.Max(0, kbps));
        payload.WriteUInt32((uint)Math.Max(0, dropped));
        payload.WriteUInt32((uint)Math.Max(0, rttMs));
        return BuildPacket(MessageType.Status, 0, payload.ToArray());
    }

    public static byte[] Pong(long timestampMicros)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, timestampMicros);
        return BuildPacket(MessageType.Pong, 0, payload);
    }

    public static byte[] Ping(long timestampMicros)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, timestampMicros);
        return BuildPacket(MessageType.Ping, 0, payload);
    }

    public static byte[] Disconnect(string reason)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(reason ?? string.Empty);
        return BuildPacket(MessageType.Disconnect, 0, payload);
    }

    public static byte[] RequestKeyframe() => BuildPacket(MessageType.RequestKeyframe, 0, Array.Empty<byte>());

    /// <summary>
    /// A variable-length Unicode text run from the tablet's soft keyboard. Typed
    /// characters are inserted with Unicode SendInput so layout and dead keys do
    /// not have to be reconstructed from virtual-key codes.
    /// </summary>
    public static byte[] Text(string text)
    {
        var payload = System.Text.Encoding.UTF8.GetBytes(text ?? string.Empty);
        return BuildPacket(MessageType.Text, 0, payload);
    }

    /// <summary>Audio frame: PCM bytes (format announced separately by <see cref="AudioFormat"/>).</summary>
    public static byte[] Audio(byte[] pcm)
    {
        return BuildPacket(MessageType.Audio, 0, pcm);
    }

    /// <summary>Announces the PCM stream the client should initialise playback with.</summary>
    public static byte[] AudioFormat(int sampleRate, int channels, int bitsPerSample)
    {
        var payload = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), channels);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8, 4), bitsPerSample);
        return BuildPacket(MessageType.AudioFormat, 0, payload);
    }


    private static byte[] BuildPacket(MessageType type, byte flags, byte[] payload)
    {
        var packet = new byte[Wire.HeaderSize + payload.Length];
        packet[0] = (byte)type;
        packet[1] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(2, 4), payload.Length);
        payload.CopyTo(packet.AsSpan(Wire.HeaderSize));
        return packet;
    }

    /// <summary>Small growable little-endian writer for payloads.</summary>
    private sealed class PayloadBuilder
    {
        private readonly List<byte> _bytes = new(64);
        public void WriteByte(byte b) => _bytes.Add(b);
        public void WriteUInt16(ushort v) { _bytes.Add((byte)v); _bytes.Add((byte)(v >> 8)); }
        public void WriteUInt32(uint v) { for (int i = 0; i < 4; i++) _bytes.Add((byte)(v >> (8 * i))); }
        public void WriteBytes(byte[] b) => _bytes.AddRange(b);
        public byte[] ToArray() => _bytes.ToArray();
    }
}
