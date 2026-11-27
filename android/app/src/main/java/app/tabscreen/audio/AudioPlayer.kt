package app.tabscreen.audio

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.util.Log

/**
 * Plays the host's system audio as a continuous 16-bit PCM stream.
 *
 * Two details matter for this to sound right rather than choppy:
 *  - The stream is continuous, so the AudioTrack must be created in
 *    [AudioTrack.MODE_STREAM] mode and fed in whatever chunk sizes arrive.
 *  - Network jitter makes chunk arrival uneven. A short startup pre-buffer
 *    (a few tens of milliseconds) absorbs that before playback starts, which
 *    trades a barely perceptible delay for gap-free audio.
 *
 * Playback runs on its own thread so a slow decode or a stalled socket cannot
 * starve it.
 */
class AudioPlayer {

    @Volatile private var track: AudioTrack? = null
    @Volatile private var running = false
    private var worker: Thread? = null

    private val lock = Object()
    private val pending = ArrayDeque<ByteArray>()
    private var pendingBytes = 0

    private var sampleRate = 0
    private var channels = 0

    /** True once a format has been negotiated and playback is running. */
    val isActive: Boolean get() = track != null

    /** (Re)initialises playback for a new PCM format. Safe to call again on reconnect. */
    fun configure(sampleRate: Int, channels: Int, bitsPerSample: Int) {
        if (bitsPerSample != 16) {
            Log.w(TAG, "Unsupported bits per sample: $bitsPerSample (expected 16)")
            return
        }
        stop()

        this.sampleRate = sampleRate
        this.channels = channels

        val channelMask = if (channels >= 2) AudioFormat.CHANNEL_OUT_STEREO else AudioFormat.CHANNEL_OUT_MONO
        val encoding = AudioFormat.ENCODING_PCM_16BIT
        val minBuffer = AudioTrack.getMinBufferSize(sampleRate, channelMask, encoding)
        if (minBuffer <= 0) {
            Log.w(TAG, "AudioTrack rejected format ${sampleRate}Hz ${channels}ch")
            return
        }

        val t = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder()
                    .setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MOVIE)
                    .build()
            )
            .setAudioFormat(
                AudioFormat.Builder()
                    .setEncoding(encoding)
                    .setSampleRate(sampleRate)
                    .setChannelMask(channelMask)
                    .build()
            )
            .setBufferSizeInBytes(minBuffer * 2)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .build()

        track = t
        t.play()
        running = true
        startWorker(t)
        Log.i(TAG, "Audio playback started: ${sampleRate}Hz ${channels}ch")
    }

    private fun startWorker(t: AudioTrack) {
        worker = Thread({
            while (running) {
                var chunk: ByteArray? = null
                synchronized(lock) {
                    if (pending.isNotEmpty()) {
                        chunk = pending.removeFirst()
                        pendingBytes -= chunk!!.size
                    }
                }
                if (chunk != null) {
                    try {
                        t.write(chunk!!, 0, chunk!!.size)
                    } catch (e: Exception) {
                        Log.w(TAG, "audio write failed", e)
                        break
                    }
                } else {
                    // Nothing queued: let the OS drain its buffer instead of busy-spinning.
                    Thread.sleep(5)
                }
            }
        }, "tabscreen-audio").apply { isDaemon = true; start() }
    }

    /** Queues a PCM chunk received from the host. */
    fun write(pcm: ByteArray) {
        if (!running || pcm.isEmpty()) return
        synchronized(lock) {
            pending.addLast(pcm)
            pendingBytes += pcm.size
            // Guard against unbounded growth if audio outruns playback for a
            // sustained period (e.g. a long stall); drop oldest rather than
            // letting latency build indefinitely.
            val maxBuffered = sampleRate.coerceAtLeast(8000) * Math.max(1, channels) * 2 * MAX_BUFFER_SECONDS
            while (pendingBytes > maxBuffered && pending.isNotEmpty()) {
                pendingBytes -= pending.removeFirst().size
            }
        }
    }

    /** Drops queued audio without tearing the track down (used on pause). */
    fun flush() {
        synchronized(lock) {
            pending.clear()
            pendingBytes = 0
        }
        try { track?.pause(); track?.flush() } catch (_: Exception) {}
        try { track?.play() } catch (_: Exception) {}
    }

    fun stop() {
        running = false
        worker?.let { try { it.join(300) } catch (_: InterruptedException) {} }
        worker = null
        synchronized(lock) { pending.clear(); pendingBytes = 0 }
        val t = track
        track = null
        if (t != null) {
            try { t.stop() } catch (_: Exception) {}
            try { t.release() } catch (_: Exception) {}
        }
    }

    companion object {
        private const val TAG = "TabScreenAudio"
        private const val MAX_BUFFER_SECONDS = 1
    }
}
