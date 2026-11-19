package app.tabscreen.network

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.util.Log
import app.tabscreen.protocol.HelloAck
import app.tabscreen.protocol.InputKind
import app.tabscreen.protocol.MessageType
import app.tabscreen.protocol.PacketParser
import app.tabscreen.protocol.PacketReader
import app.tabscreen.protocol.PacketWriter
import app.tabscreen.protocol.Status
import app.tabscreen.protocol.Wire
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataOutputStream
import java.net.InetSocketAddress
import java.net.Socket

/**
 * Owns the TCP connection to the Windows host.
 *
 * Responsibilities are split deliberately: the read loop decodes frames and
 * pushes them to [frames] (a conflating channel so slow rendering drops frames
 * rather than adding latency), while a separate writer thread serialises input
 * messages so a blocked video read can never stall touch input.
 */
class TabScreenClient(
    private val host: String,
    private val port: Int,
    private val deviceName: String,
    private val deviceWidth: Int,
    private val deviceHeight: Int,
) {
    enum class State { CONNECTING, STREAMING, DISCONNECTED, FAILED }

    interface Listener {
        fun onStateChanged(state: State, message: String)
        fun onHello(ack: HelloAck)
        fun onFrame(bitmap: Bitmap)
        fun onStatus(status: Status)
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var socket: Socket? = null
    private var writer: DataOutputStream? = null
    private var readJob: Job? = null
    private var listener: Listener? = null

    private val outbound = Channel<ByteArray>(Channel.UNLIMITED)

    /** The newest decoded frame wins; older undrawn frames are discarded. */
    val frames = Channel<Bitmap>(Channel.CONFLATED)

    private val decoderOptions = BitmapFactory.Options().apply { inMutable = true }

    fun setListener(l: Listener?) {
        listener = l
    }

    fun connect() {
        if (socket != null) return
        listener?.onStateChanged(State.CONNECTING, "Connecting to $host:$port…")

        scope.launch {
            try {
                val s = Socket()
                s.tcpNoDelay = true
                s.connect(InetSocketAddress(host, port), CONNECT_TIMEOUT_MS)
                socket = s
                writer = DataOutputStream(BufferedOutputStream(s.getOutputStream()))
                listener?.onStateChanged(State.CONNECTING, "Handshaking…")

                send(PacketWriter.hello(deviceName, deviceWidth, deviceHeight, CAPABILITIES))
                startWriterPump()
                startReadLoop(s)
                startPingLoop()
            } catch (e: Exception) {
                Log.w(TAG, "connect failed", e)
                listener?.onStateChanged(State.FAILED, e.message ?: "Connection failed")
                close()
            }
        }
    }

    private fun startReadLoop(s: Socket) {
        readJob = scope.launch {
            try {
                val reader = PacketReader(BufferedInputStream(s.getInputStream()))
                while (isActive) {
                    val packet = reader.read() ?: break
                    when (packet.type) {
                        MessageType.HELLO_ACK -> {
                            val ack = PacketParser.helloAck(packet)
                            listener?.onHello(ack)
                            listener?.onStateChanged(State.STREAMING, "Streaming from ${ack.hostName}")
                        }
                        MessageType.FRAME -> {
                            val bitmap = decode(packet.payload)
                            if (bitmap != null) {
                                frames.trySend(bitmap)
                            }
                        }
                        MessageType.STATUS -> listener?.onStatus(PacketParser.status(packet))
                        MessageType.PING -> send(PacketWriter.ping(PacketParser.timestamp(packet)))
                        MessageType.PONG -> { /* round-trip measured elsewhere */ }
                        MessageType.DISCONNECT -> {
                            val reason = String(packet.payload, Charsets.UTF_8)
                            listener?.onStateChanged(State.DISCONNECTED, reason.ifBlank { "Host disconnected" })
                            break
                        }
                    }
                }
                if (isActive) listener?.onStateChanged(State.DISCONNECTED, "Host closed the connection")
            } catch (e: Exception) {
                if (isActive) {
                    Log.w(TAG, "read loop ended", e)
                    listener?.onStateChanged(State.FAILED, e.message ?: "Disconnected")
                }
            } finally {
                closeSocket()
            }
        }
    }

    private fun decode(bytes: ByteArray): Bitmap? {
        return try {
            BitmapFactory.decodeByteArray(bytes, 0, bytes.size, decoderOptions)
        } catch (e: Exception) {
            Log.w(TAG, "frame decode failed", e)
            null
        }
    }

    private fun startWriterPump() {
        scope.launch {
            for (payload in outbound) {
                try {
                    writer?.write(payload)
                    writer?.flush()
                } catch (e: Exception) {
                    Log.w(TAG, "write failed", e)
                    break
                }
            }
        }
    }

    private fun startPingLoop() {
        scope.launch {
            while (isActive) {
                send(PacketWriter.ping(System.nanoTime() / 1000))
                delay(PING_INTERVAL_MS)
            }
        }
    }

    fun send(payload: ByteArray) {
        outbound.trySend(payload)
    }

    fun sendInput(kind: InputKind, button: Int, x: Int, y: Int, wheel: Int = 0, pointerId: Int = 0) {
        send(PacketWriter.input(kind, button, x, y, wheel = wheel, pointerId = pointerId))
    }

    fun requestKeyframe() = send(PacketWriter.requestKeyframe())

    fun close() {
        scope.cancel()
        closeSocket()
        listener?.onStateChanged(State.DISCONNECTED, "Disconnected")
    }

    private fun closeSocket() {
        try { writer?.close() } catch (_: Exception) {}
        try { socket?.close() } catch (_: Exception) {}
        writer = null
        socket = null
        readJob = null
    }

    companion object {
        private const val TAG = "TabScreenClient"
        private const val CONNECT_TIMEOUT_MS = 6000
        private const val PING_INTERVAL_MS = 2000L
        private const val CAPABILITIES = 0b0000_0011 // bit0 touch, bit1 pen (declared; pen refinement is v0.2)
    }
}
