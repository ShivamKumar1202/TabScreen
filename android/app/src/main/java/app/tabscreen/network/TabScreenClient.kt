package app.tabscreen.network

import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.Handler
import android.os.Looper
import android.util.Log
import app.tabscreen.audio.AudioPlayer
import app.tabscreen.protocol.AudioFormat as WireAudioFormat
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
    private val mainHandler = Handler(Looper.getMainLooper())
    private val audioPlayer = AudioPlayer()
    @Volatile private var lastPacketAt = 0L
    @Volatile private var streaming = false
    @Volatile private var appForeground = true

    private val outbound = Channel<ByteArray>(Channel.UNLIMITED)

    /** The newest decoded frame wins; older undrawn frames are discarded. */
    val frames = Channel<Bitmap>(Channel.CONFLATED)

    private val decoderOptions = BitmapFactory.Options().apply { inMutable = true }

    fun setListener(l: Listener?) {
        listener = l
    }

    /**
     * Delivers a callback on the main thread. The read/connect loops run on
     * Dispatchers.IO, and the listener writes to views, which must only happen
     * on the main thread — calling it directly throws CalledFromWrongThread.
     * A listener exception is contained here so it can never tear down the
     * connection or crash the process; failures stay inside the UI layer.
     */
    private fun notify(block: Listener.() -> Unit) {
        if (listener == null) return
        mainHandler.post {
            try {
                listener?.block()
            } catch (t: Throwable) {
                Log.w(TAG, "listener callback failed", t)
            }
        }
    }

    fun connect() {
        if (socket != null) return
        notify { onStateChanged(State.CONNECTING, "Connecting to $host:$port…") }

        scope.launch {
            try {
                val s = Socket()
                s.tcpNoDelay = true
                // OS-level dead-peer detection. This is the correct backstop for
                // a peer that genuinely vanished: the kernel probes the
                // connection and surfaces a real error, instead of us guessing
                // from how long the app has been quiet.
                try {
                    s.keepAlive = true
                } catch (_: Exception) { }
                s.connect(InetSocketAddress(host, port), CONNECT_TIMEOUT_MS)
                socket = s
                writer = DataOutputStream(BufferedOutputStream(s.getOutputStream()))
                notify { onStateChanged(State.CONNECTING, "Handshaking…") }

                send(PacketWriter.hello(deviceName, deviceWidth, deviceHeight, CAPABILITIES))
                startWriterPump()
                startReadLoop(s)
                startPingLoop()
                startLivenessWatchdog()
            } catch (e: Exception) {
                Log.w(TAG, "connect failed", e)
                val reason = when (e) {
                    is java.net.SocketTimeoutException -> "Timed out reaching $host:$port"
                    is java.net.ConnectException -> "Cannot reach $host:$port (check the address and the Windows firewall)"
                    is java.net.UnknownHostException -> "Unknown address $host"
                    else -> e.message ?: "Connection failed"
                }
                notify { onStateChanged(State.FAILED, reason) }
                close()
            }
        }
    }

    private fun startReadLoop(s: Socket) {
        readJob = scope.launch {
            var terminalStateReported = false
            try {
                val reader = PacketReader(BufferedInputStream(s.getInputStream()))
                while (isActive) {
                    val packet = reader.read() ?: break
                    when (packet.type) {
                        MessageType.HELLO_ACK -> {
                            val ack = PacketParser.helloAck(packet)
                            streaming = true
                            // Baseline liveness at the handshake, so a host that
                            // falls silent immediately is still measured fairly.
                            lastPacketAt = System.currentTimeMillis()
                            notify { onHello(ack) }
                            notify { onStateChanged(State.STREAMING, "Streaming from ${ack.hostName}") }
                        }
                        MessageType.FRAME -> {
                            // Any inbound traffic proves the host is alive;
                            // liveness is judged on this, never the frame rate.
                            lastPacketAt = System.currentTimeMillis()
                            val bitmap = decode(packet.payload)
                            if (bitmap != null) {
                                frames.trySend(bitmap)
                            }
                        }
                        MessageType.STATUS -> {
                            lastPacketAt = System.currentTimeMillis()
                            val status = PacketParser.status(packet)
                            notify { onStatus(status) }
                        }
                        MessageType.AUDIO_FORMAT -> {
                            val fmt: WireAudioFormat = PacketParser.audioFormat(packet)
                            audioPlayer.configure(fmt.sampleRate, fmt.channels, fmt.bitsPerSample)
                        }
                        MessageType.AUDIO -> audioPlayer.write(packet.payload)
                        MessageType.PING -> send(PacketWriter.ping(PacketParser.timestamp(packet)))
                        MessageType.PONG -> { /* round-trip measured elsewhere */ }
                        MessageType.DISCONNECT -> {
                            val reason = String(packet.payload, Charsets.UTF_8)
                            terminalStateReported = true
                            notify { onStateChanged(State.DISCONNECTED, reason.ifBlank { "Host disconnected" }) }
                            break
                        }
                    }
                }
                if (isActive && !terminalStateReported) {
                    notify { onStateChanged(State.DISCONNECTED, "Host closed the connection") }
                }
            } catch (e: Exception) {
                if (isActive) {
                    Log.w(TAG, "read loop ended", e)
                    notify { onStateChanged(State.FAILED, e.message ?: "Disconnected") }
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

    /**
     * Confirms the host is still there. This deliberately does NOT watch the
     * frame rate.
     *
     * A Wi-Fi link can legitimately go quiet for several seconds (power save,
     * roaming between access points, a busy channel) without the connection
     * being dead. Killing the session for that is worse than waiting: the user
     * sees a working picture replaced by an error. So the only signal counted
     * here is "not one byte from the host", which the host's own traffic (frames,
     * status, pongs) always populates while it is alive, and which we give a
     * generous window to arrive in.
     *
     * A peer that truly vanished is caught by the OS-level TCP keepalive set on
     * the socket, which raises a real error on the read instead of us guessing.
     */
    private fun startLivenessWatchdog() {
        scope.launch {
            while (isActive) {
                delay(LIVENESS_CHECK_MS)
                // Do not judge while backgrounded: Android may freeze the whole
                // process, and silence there says nothing about the peer.
                if (!appForeground) continue
                val seen = lastPacketAt
                if (seen == 0L) continue
                val idle = System.currentTimeMillis() - seen
                if (idle > LIVENESS_TIMEOUT_MS) {
                    Log.w(TAG, "no data from host for ${idle}ms; the link appears dead")
                    notify { onStateChanged(State.DISCONNECTED, "Connection lost (host stopped responding)") }
                    closeSocket()
                    break
                }
            }
        }
    }

    /** Must be kept in sync with the activity's foreground state. */
    /**
     * Tells the client whether the app is visible.
     *
     * Returning to the foreground resets the liveness baseline. The watchdog is
     * suspended while backgrounded, so data stops being judged but the clock
     * does not stop running — without this reset, a session that was healthy the
     * whole time would be declared dead the moment the user came back, purely
     * because the timestamp was old.
     */
    fun setForeground(foreground: Boolean) {
        if (foreground && !appForeground) {
            lastPacketAt = System.currentTimeMillis()
        }
        appForeground = foreground
        // Tell the host either way: when hidden it stops encoding frames for us
        // and stops expecting our input; when visible it resumes immediately.
        send(PacketWriter.visibility(foreground))
    }

    fun send(payload: ByteArray) {
        outbound.trySend(payload)
    }

    fun sendInput(kind: InputKind, button: Int, x: Int, y: Int, wheel: Int = 0, pointerId: Int = 0) {
        send(PacketWriter.input(kind, button, x, y, wheel = wheel, pointerId = pointerId))
    }

    /** Sends a Unicode text run from the on-screen keyboard. */
    fun sendText(text: String) {
        if (text.isEmpty()) return
        send(PacketWriter.text(text))
    }

    /** Sends a single virtual-key press (down+up), e.g. Backspace or Enter. */
    fun sendKey(vk: Int) {
        send(PacketWriter.input(InputKind.KEY_DOWN, 0, 0, 0, keyCode = vk))
        send(PacketWriter.input(InputKind.KEY_UP, 0, 0, 0, keyCode = vk))
    }

    fun requestKeyframe() = send(PacketWriter.requestKeyframe())

    /**
     * Says goodbye before tearing the socket down, so the host releases our
     * connection immediately instead of holding a half-open socket. Without
     * this, the next connect can be refused or stalled while the host waits for
     * a client that has already gone.
     */
    fun disconnect(reason: String = "User disconnected") {
        try {
            writer?.write(PacketWriter.disconnect(reason))
            writer?.flush()
        } catch (_: Exception) { }
        close()
    }

    /**
     * Tears the session down. Does not emit a state change itself: callers that
     * want to report disconnection do so explicitly, so a teardown never
     * overwrites the real failure reason with a generic "Disconnected".
     */
    fun close() {
        scope.cancel()
        audioPlayer.stop()
        closeSocket()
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
        /** How often liveness is checked. */
        private const val LIVENESS_CHECK_MS = 2000L
        /**
         * Total silence from the host before the session is considered dead.
         * Deliberately very generous: Wi-Fi power save and roaming can stall for
         * many seconds, and dropping a live session is worse than waiting. The
         * host sends status every second even when nothing changes, so this is
         * far beyond any healthy gap.
         */
        private const val LIVENESS_TIMEOUT_MS = 30_000L
        private const val CAPABILITIES = 0b0000_0011 // bit0 touch, bit1 pen (declared; pen refinement is v0.2)
    }
}
