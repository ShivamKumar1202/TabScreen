package app.tabscreen

import android.graphics.Bitmap
import android.os.Bundle
import android.view.GestureDetector
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import androidx.appcompat.app.AppCompatActivity
import app.tabscreen.databinding.ActivityDisplayBinding
import app.tabscreen.network.TabScreenClient
import app.tabscreen.protocol.HelloAck
import app.tabscreen.protocol.InputKind
import app.tabscreen.protocol.Status
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/**
 * The full-screen streaming surface. Owns the client, drains decoded frames onto
 * the [app.tabscreen.ui.ScreenView], and translates touch/scroll gestures into
 * normalized input events for the Windows host.
 */
class DisplayActivity : AppCompatActivity(), TabScreenClient.Listener {

    private lateinit var binding: ActivityDisplayBinding
    private var client: TabScreenClient? = null
    private val uiScope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private var framePump: Job? = null

    private var hostName = ""
    private var frameWidth = 0
    private var frameHeight = 0

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityDisplayBinding.inflate(layoutInflater)
        setContentView(binding.root)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        val host = intent.getStringExtra(EXTRA_HOST) ?: run { finish(); return }
        val port = intent.getIntExtra(EXTRA_PORT, app.tabscreen.protocol.Wire.DEFAULT_PORT)

        val metrics = resources.displayMetrics
        client = TabScreenClient(host, port, android.os.Build.MODEL, metrics.widthPixels, metrics.heightPixels).also {
            it.setListener(this)
            it.connect()
        }

        wireTouch()
        binding.disconnectButton.setOnClickListener { finish() }
    }

    override fun onHello(ack: HelloAck) {
        hostName = ack.hostName
        frameWidth = ack.frameWidth
        frameHeight = ack.frameHeight
        binding.overlayStatus.text = "Streaming · ${ack.frameWidth}×${ack.frameHeight} · ${ack.encoderName}"
        beginFramePump()
        // Hide the chip shortly after the first frames arrive.
        binding.overlayBar.postDelayed({
            if (!isFinishing) binding.overlayBar.visibility = View.GONE
        }, 2500)
    }

    private fun beginFramePump() {
        if (framePump != null) return
        val c = client ?: return
        framePump = uiScope.launch {
            while (isActive) {
                val bitmap = c.frames.receiveCatching().getOrNull() ?: continue
                binding.screenView.setFrame(bitmap)
            }
        }
    }

    override fun onFrame(bitmap: Bitmap) {
        // Frames are delivered through the conflating channel and drained by the pump.
    }

    override fun onStatus(status: Status) {
        if (status.state == app.tabscreen.protocol.SessionState.PAUSED) {
            binding.overlayBar.visibility = View.VISIBLE
            binding.overlayStatus.text = "Paused by host"
        }
        binding.overlayStatus.text = "${status.actualFps} fps · ${status.bitrateKbps} kbps"
    }

    override fun onStateChanged(state: TabScreenClient.State, message: String) {
        binding.overlayStatus.text = message
        when (state) {
            TabScreenClient.State.FAILED, TabScreenClient.State.DISCONNECTED -> {
                binding.overlayBar.visibility = View.VISIBLE
                uiScope.launch {
                    delay(2000)
                    if (!isFinishing) finish()
                }
            }
            else -> Unit
        }
    }

    private fun wireTouch() {
        val view = binding.screenView
        val gestureDetector = GestureDetector(this, object : GestureDetector.SimpleOnGestureListener() {
            override fun onScroll(e1: MotionEvent?, e2: MotionEvent, distanceX: Float, distanceY: Float): Boolean {
                // Two-finger scroll sends wheel events; single-finger drag moves the pointer.
                if (e2.pointerCount >= 2) {
                    val (nx, ny) = normalize(e2.x, e2.y)
                    val wheel = if (distanceY > 0) SCROLL_STEP else -SCROLL_STEP
                    client?.sendInput(InputKind.SCROLL, 0, nx, ny, wheel = wheel)
                    return true
                }
                return false
            }
        })

        var lastMoveTime = 0L

        view.setOnTouchListener { _, event ->
            gestureDetector.onTouchEvent(event)
            val (nx, ny) = normalize(event.x, event.y)

            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    binding.screenView.setCursor(nx / 65535f, ny / 65535f)
                    client?.sendInput(InputKind.POINTER_MOVE, 0, nx, ny)
                    client?.sendInput(InputKind.POINTER_DOWN, BUTTON_LEFT, nx, ny)
                    binding.overlayBar.visibility = View.GONE
                }
                MotionEvent.ACTION_MOVE -> {
                    if (event.pointerCount >= 2) return@setOnTouchListener true // handled by gesture detector
                    val now = System.currentTimeMillis()
                    if (now - lastMoveTime >= MOVE_THROTTLE_MS) {
                        lastMoveTime = now
                        binding.screenView.setCursor(nx / 65535f, ny / 65535f)
                        client?.sendInput(InputKind.POINTER_MOVE, 0, nx, ny)
                    }
                }
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    client?.sendInput(InputKind.POINTER_UP, BUTTON_LEFT, nx, ny)
                }
            }
            true
        }
    }

    /** Maps a view-space touch to normalized 0..65535 coordinates within the image. */
    private fun normalize(x: Float, y: Float): Pair<Int, Int> {
        val rect = binding.screenView.imageRect
        if (rect.width() <= 0f || rect.height() <= 0f) return Pair(32767, 32767)
        val nx = ((x - rect.left) / rect.width()).coerceIn(0f, 1f)
        val ny = ((y - rect.top) / rect.height()).coerceIn(0f, 1f)
        return Pair((nx * 65535f).toInt(), (ny * 65535f).toInt())
    }

    override fun onDestroy() {
        super.onDestroy()
        framePump?.cancel()
        uiScope.cancel()
        client?.close()
        client = null
    }

    companion object {
        const val EXTRA_HOST = "host"
        const val EXTRA_PORT = "port"
        private const val BUTTON_LEFT = 1
        private const val SCROLL_STEP = 120
        private const val MOVE_THROTTLE_MS = 16L
    }
}
