package app.tabscreen.protocol

import java.io.EOFException
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Wire message identifiers. Must match TabScreen.Core/Protocol/Wire.cs and protocol/README.md. */
object MessageType {
    const val HELLO: Byte = 1
    const val HELLO_ACK: Byte = 2
    const val FRAME: Byte = 3
    const val INPUT: Byte = 4
    const val PING: Byte = 5
    const val PONG: Byte = 6
    const val STATUS: Byte = 7
    const val REQUEST_KEYFRAME: Byte = 8
    const val DISCONNECT: Byte = 9
    const val AUDIO: Byte = 10
    const val AUDIO_FORMAT: Byte = 11
    const val TEXT: Byte = 12
    const val CLIENT_VISIBILITY: Byte = 13
}

object Wire {
    const val PROTOCOL_MAJOR: Byte = 1
    const val PROTOCOL_MINOR: Byte = 0
    const val HEADER_SIZE = 6
    const val FLAG_JPEG: Byte = 0x01
    const val DEFAULT_PORT = 1445
}

enum class InputKind(val id: Byte) {
    POINTER_MOVE(0),
    POINTER_DOWN(1),
    POINTER_UP(2),
    SCROLL(3),
    KEY_DOWN(4),
    KEY_UP(5),
}

enum class SessionState(val id: Byte) {
    IDLE(0), STREAMING(1), PAUSED(2), FAILED(3);

    companion object {
        fun from(id: Byte): SessionState = entries.firstOrNull { it.id == id } ?: IDLE
    }
}

data class Packet(val type: Byte, val flags: Byte, val payload: ByteArray)

data class HelloAck(
    val protocolMajor: Int,
    val protocolMinor: Int,
    val hostName: String,
    val frameWidth: Int,
    val frameHeight: Int,
    val targetFps: Int,
    val encoderName: String,
)

data class Status(
    val state: SessionState,
    val message: String,
    val actualFps: Int,
    val bitrateKbps: Int,
    val droppedFrames: Int,
    val roundTripMs: Int,
)

data class AudioFormat(
    val sampleRate: Int,
    val channels: Int,
    val bitsPerSample: Int,
)

/** Reads length-prefixed packets from a socket stream. */
class PacketReader(private val input: InputStream, private val maxPayload: Int = 32 * 1024 * 1024) {

    /** Returns null on clean EOF. Throws [EOFException] on a truncated read. */
    fun read(): Packet? {
        val header = ByteArray(Wire.HEADER_SIZE)
        var headerRead = 0
        while (headerRead < Wire.HEADER_SIZE) {
            val n = input.read(header, headerRead, Wire.HEADER_SIZE - headerRead)
            if (n <= 0) {
                if (headerRead == 0) return null
                throw EOFException("closed mid-header")
            }
            headerRead += n
        }

        val type = header[0]
        val flags = header[1]
        val length = ByteBuffer.wrap(header, 2, 4).order(ByteOrder.LITTLE_ENDIAN).int
        require(length in 0..maxPayload) { "payload length $length exceeds limit" }

        val payload = ByteArray(length)
        var read = 0
        while (read < length) {
            val n = input.read(payload, read, length - read)
            if (n <= 0) throw EOFException("closed mid-payload")
            read += n
        }
        return Packet(type, flags, payload)
    }
}

object PacketWriter {
    fun hello(deviceName: String, deviceWidth: Int, deviceHeight: Int, capabilities: Int): ByteArray {
        val name = deviceName.toByteArray(Charsets.UTF_8)
        val buf = ByteBuffer.allocate(6 + name.size + 4 + 4 + 1).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(Wire.PROTOCOL_MAJOR)
        buf.put(Wire.PROTOCOL_MINOR)
        buf.putShort(name.size.toShort())
        buf.put(name)
        buf.putInt(deviceWidth)
        buf.putInt(deviceHeight)
        buf.put(capabilities.toByte())
        return build(MessageType.HELLO, 0, buf.array())
    }

    fun input(
        kind: InputKind,
        button: Int,
        x: Int,
        y: Int,
        wheel: Int = 0,
        keyCode: Int = 0,
        modifiers: Int = 0,
        pointerId: Int = 0,
    ): ByteArray {
        // kind(1) + button(1) + reserved(2) + x(4) + y(4) + wheel(4) +
        // keyCode(4) + modifiers(4) + pointerId(4) = 28 bytes.
        val buf = ByteBuffer.allocate(28).order(ByteOrder.LITTLE_ENDIAN)
        buf.put(kind.id)
        buf.put(button.toByte())
        buf.putShort(0)
        buf.putInt(x.coerceIn(0, 65535))
        buf.putInt(y.coerceIn(0, 65535))
        buf.putInt(wheel)
        buf.putInt(keyCode)
        buf.putInt(modifiers)
        buf.putInt(pointerId)
        return build(MessageType.INPUT, 0, buf.array())
    }

    fun ping(timestampMicros: Long): ByteArray {
        val buf = ByteBuffer.allocate(8).order(ByteOrder.LITTLE_ENDIAN)
        buf.putLong(timestampMicros)
        return build(MessageType.PING, 0, buf.array())
    }

    fun requestKeyframe(): ByteArray = build(MessageType.REQUEST_KEYFRAME, 0, ByteArray(0))

    /**
     * Tells the host whether the tablet is actually showing the stream. When it
     * is not, the host stops encoding frames for us (they would only fill a
     * buffer nobody reads) and knows that silence from us is expected, not a
     * sign the app has died.
     */
    fun visibility(visible: Boolean): ByteArray =
        build(MessageType.CLIENT_VISIBILITY, 0, byteArrayOf(if (visible) 1 else 0))

    fun text(text: String): ByteArray = build(MessageType.TEXT, 0, text.toByteArray(Charsets.UTF_8))

    fun disconnect(reason: String): ByteArray =
        build(MessageType.DISCONNECT, 0, reason.toByteArray(Charsets.UTF_8))

    private fun build(type: Byte, flags: Int, payload: ByteArray): ByteArray {
        val header = ByteBuffer.allocate(Wire.HEADER_SIZE).order(ByteOrder.LITTLE_ENDIAN)
        header.put(type)
        header.put(flags.toByte())
        header.putInt(payload.size)
        return header.array() + payload
    }
}

object PacketParser {
    fun helloAck(packet: Packet): HelloAck {
        val b = ByteBuffer.wrap(packet.payload).order(ByteOrder.LITTLE_ENDIAN)
        val major = b.get().toInt() and 0xFF
        val minor = b.get().toInt() and 0xFF
        val nameLen = b.short.toInt() and 0xFFFF
        val name = String(packet.payload, b.position(), nameLen, Charsets.UTF_8)
        b.position(b.position() + nameLen)
        val w = b.int
        val h = b.int
        val fps = b.int
        val encLen = b.short.toInt() and 0xFFFF
        val enc = String(packet.payload, b.position(), encLen, Charsets.UTF_8)
        return HelloAck(major, minor, name, w, h, fps, enc)
    }

    fun status(packet: Packet): Status {
        val b = ByteBuffer.wrap(packet.payload).order(ByteOrder.LITTLE_ENDIAN)
        val state = SessionState.from(b.get())
        val msgLen = b.short.toInt() and 0xFFFF
        val msg = String(packet.payload, b.position(), msgLen, Charsets.UTF_8)
        b.position(b.position() + msgLen)
        return Status(state, msg, b.int, b.int, b.int, b.int)
    }

    fun timestamp(packet: Packet): Long {
        require(packet.payload.size >= 8) { "timestamp payload too short" }
        return ByteBuffer.wrap(packet.payload).order(ByteOrder.LITTLE_ENDIAN).long
    }

    fun audioFormat(packet: Packet): AudioFormat {
        val b = ByteBuffer.wrap(packet.payload).order(ByteOrder.LITTLE_ENDIAN)
        return AudioFormat(b.int, b.int, b.int)
    }
}
