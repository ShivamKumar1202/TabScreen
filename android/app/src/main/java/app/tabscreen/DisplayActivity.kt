package app.tabscreen

import android.content.Context
import android.graphics.Bitmap
import android.os.Bundle
import android.text.Editable
import android.text.TextWatcher
import android.view.MotionEvent
import android.view.View
import android.view.WindowManager
import android.view.inputmethod.InputMethodManager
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

    /** When true, a single-finger vertical drag scrolls instead of tapping/dragging. */
    private var oneFingerScroll = false

    /** True when this session runs over an SSH tunnel that this activity owns. */
    private var keepTunnel = false

    /** True while the stream is actually connected and receiving frames. */
    private var sessionAlive = false

    /** True when the last session ended and should be rebuilt on the next resume. */
    private var needsReconnect = false

    /** True while this activity is visible; used to decide the end-of-session path. */
    private var inForeground = true

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        binding = ActivityDisplayBinding.inflate(layoutInflater)
        setContentView(binding.root)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)

        val host = intent.getStringExtra(EXTRA_HOST) ?: run { finish(); return }
        val port = intent.getIntExtra(EXTRA_PORT, app.tabscreen.protocol.Wire.DEFAULT_PORT)
        keepTunnel = intent.getBooleanExtra(EXTRA_KEEP_TUNNEL, false)

        val metrics = resources.displayMetrics
        client = TabScreenClient(host, port, android.os.Build.MODEL, metrics.widthPixels, metrics.heightPixels).also {
            it.setListener(this)
            it.setForeground(true)
            it.connect()
        }

        wireTouch()
        wireKeyboard()
        wireToolBar()
        restoreBallPosition()
        binding.disconnectButton.setOnClickListener { finish() }
    }

    /**
     * Android may freeze the app in the background. Coming back to a socket that
     * is dead would leave the last frame looking live.
     *
     * Crucially this must NOT reconnect on the first resume: onResume runs
     * immediately after onCreate, before the initial HelloAck has arrived, so
     * "not yet streaming" looks identical to "connection died" and every launch
     * would open a second connection that replaces the first.
     *
     * Reconnect only when the client has positively reported that an established
     * session ended. [needsReconnect] is set from a real signal, never inferred
     * from timing.
     */
    override fun onResume() {
        super.onResume()
        inForeground = true
        client?.setForeground(true)
        if (needsReconnect && client != null) {
            needsReconnect = false
            reconnect()
        }
    }

    override fun onPause() {
        super.onPause()
        inForeground = false
        client?.setForeground(false)
    }

    private fun reconnect() {
        val host = intent.getStringExtra(EXTRA_HOST) ?: return
        val port = intent.getIntExtra(EXTRA_PORT, app.tabscreen.protocol.Wire.DEFAULT_PORT)
        val metrics = resources.displayMetrics
        sessionAlive = false
        binding.overlayStatus.text = "Reconnecting…"
        showTopBar()

        val old = client
        client = TabScreenClient(host, port, android.os.Build.MODEL, metrics.widthPixels, metrics.heightPixels).also {
            it.setListener(this)
            it.setForeground(true)
            it.connect()
        }
        // Drop the stale client last, so its late callbacks cannot fight the new
        // one for the listener slot.
        old?.setListener(null)
        old?.close()
    }

    override fun onHello(ack: HelloAck) {
        hostName = ack.hostName
        frameWidth = ack.frameWidth
        frameHeight = ack.frameHeight
        binding.overlayStatus.text = "Streaming · ${ack.frameWidth}×${ack.frameHeight} · ${ack.encoderName}"
        beginFramePump()
        // The chip is hidden by onStateChanged(STREAMING) shortly after frames start.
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
            binding.overlayStatus.text = "Paused by host"
        } else {
            binding.overlayStatus.text = "${status.actualFps} fps · ${status.bitrateKbps} kbps"
        }
    }

    override fun onStateChanged(state: TabScreenClient.State, message: String) {
        when (state) {
            TabScreenClient.State.DISCONNECTED, TabScreenClient.State.FAILED -> {
                sessionAlive = false
                framePump?.cancel()
                framePump = null

                // While backgrounded, do not yank the user out of the app: just
                // remember that this session ended so onResume rebuilds it.
                if (!inForeground && state == TabScreenClient.State.DISCONNECTED) {
                    needsReconnect = true
                    return
                }

                binding.overlayStatus.text = message
                showTopBar()
                binding.disconnectButton.text = "Back"

                if (state == TabScreenClient.State.DISCONNECTED) {
                    // Clean end (host stopped, or link lost while watching):
                    // show why briefly, then return to the connect screen.
                    uiScope.launch {
                        delay(RETURN_TO_CONNECT_DELAY_MS)
                        if (!isFinishing) finish()
                    }
                }
                // FAILED stays on screen with its reason so it is diagnosable.
            }
            TabScreenClient.State.STREAMING -> {
                binding.overlayStatus.text = message
                sessionAlive = true
                // The idle timer started by showTopBar() hides the bar shortly,
                // once the user has had a moment to read "Streaming".
                scheduleTopBarHide()
            }
            else -> Unit
        }
    }

    private fun wireTouch() {
        val view = binding.screenView

        var lastMoveTime = 0L
        // Sub-notch wheel remainder. Windows wheel deltas are whole 120-unit
        // notches; carrying the fraction between events is what turns a jumpy
        // scroll into a smooth one instead of dropping small movements.
        var wheelCarry = 0f
        var lastScrollY = 0f
        // True while the current gesture is a scroll rather than a drag.
        var scrolling = false

        fun emitScroll(dyPixels: Float, perNotch: Float, x: Float, y: Float) {
            // Drag-to-scroll: the content follows the finger. A downward finger
            // movement (positive dy) scrolls the content up the page, which in
            // Windows wheel terms is a negative delta. This is the intuitive
            // direction users expect from touch, and the opposite of the
            // earlier mapping.
            val notches = (dyPixels / perNotch) * SCROLL_NOTCH
            wheelCarry += notches
            val whole = wheelCarry.toInt()
            if (whole == 0) return
            wheelCarry -= whole
            val (sx, sy) = normalize(x, y)
            client?.sendInput(InputKind.SCROLL, 0, sx, sy, wheel = whole)
        }

        fun beginScroll(y: Float) {
            scrolling = true
            lastScrollY = y
            wheelCarry = 0f
        }

        fun meanY(e: MotionEvent): Float {
            var sum = 0f
            for (i in 0 until e.pointerCount) sum += e.getY(i)
            return sum / e.pointerCount
        }

        view.setOnTouchListener { _, event ->
            val (nx, ny) = normalize(event.x, event.y)
            val oneFingerMode = oneFingerScroll && event.pointerCount <= 1

            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    binding.screenView.setCursor(nx / 65535f, ny / 65535f)
                    // Always position the remote pointer; whether this is a
                    // click or a scroll is decided by what the finger does next.
                    client?.sendInput(InputKind.POINTER_MOVE, 0, nx, ny)
                    if (oneFingerMode) {
                        beginScroll(event.y)
                    } else {
                        scrolling = false
                        client?.sendInput(InputKind.POINTER_DOWN, BUTTON_LEFT, nx, ny)
                    }
                    scheduleTopBarHide()
                }
                MotionEvent.ACTION_POINTER_DOWN -> {
                    // A second finger arrived. Whatever the first finger was
                    // doing (drag or one-finger scroll), switch to a two-finger
                    // scroll and release any button that was held down.
                    if (event.pointerCount == 2) {
                        if (!oneFingerMode && !scrolling) {
                            client?.sendInput(InputKind.POINTER_UP, BUTTON_LEFT, nx, ny)
                        }
                        beginScroll(meanY(event))
                    }
                }

                MotionEvent.ACTION_MOVE -> {
                    if (event.pointerCount >= 2) {
                        if (!scrolling) return@setOnTouchListener true
                        val m = meanY(event)
                        val dy = m - lastScrollY
                        lastScrollY = m
                        emitScroll(dy, TWO_FINGER_SCROLL_PIXELS_PER_NOTCH, event.x, event.y)
                        return@setOnTouchListener true
                    }

                    if (oneFingerMode) {
                        if (!scrolling) return@setOnTouchListener true
                        val dy = event.y - lastScrollY
                        lastScrollY = event.y
                        emitScroll(dy, ONE_FINGER_SCROLL_PIXELS_PER_NOTCH, event.x, event.y)
                        return@setOnTouchListener true
                    }

                    val now = System.currentTimeMillis()
                    if (now - lastMoveTime >= MOVE_THROTTLE_MS) {
                        lastMoveTime = now
                        binding.screenView.setCursor(nx / 65535f, ny / 65535f)
                        client?.sendInput(InputKind.POINTER_MOVE, 0, nx, ny)
                    }
                }

                MotionEvent.ACTION_POINTER_UP -> {
                    // Dropping back to one finger ends the two-finger scroll.
                    if (event.pointerCount == 2) {
                        scrolling = false
                        wheelCarry = 0f
                    }
                }

                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                    if (!scrolling) {
                        client?.sendInput(InputKind.POINTER_UP, BUTTON_LEFT, nx, ny)
                    }
                    scrolling = false
                    wheelCarry = 0f
                }
            }
            true
        }
    }

    /** Shows the soft keyboard and streams everything typed into the PC. */
    private fun wireKeyboard() {
        val sink = binding.keyboardSink
        var lastLength = 0
        var suppressWatcher = false

        sink.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) = Unit
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) = Unit
            override fun afterTextChanged(s: Editable?) {
                // Our own buffer reset re-enters this callback; ignore it or we
                // would emit a burst of spurious Backspaces.
                if (suppressWatcher) return

                val text = s?.toString().orEmpty()
                val nowLength = text.length
                if (nowLength > lastLength) {
                    // Typed or IME-committed characters: send only the new tail.
                    client?.sendText(text.substring(lastLength))
                } else if (nowLength < lastLength) {
                    // Deletion cannot be expressed as text, so send Backspace
                    // once per removed character.
                    repeat(lastLength - nowLength) { client?.sendKey(KEY_BACKSPACE) }
                }

                // Keep the local buffer short so it cannot grow without bound;
                // the remote side has already received everything sent.
                if (nowLength > KEY_BUFFER_LIMIT) {
                    suppressWatcher = true
                    sink.setText("")
                    sink.setSelection(0)
                    suppressWatcher = false
                    lastLength = 0
                } else {
                    lastLength = nowLength
                }
            }
        })
    }

    private fun showKeyboard() {
        binding.keyboardSink.requestFocus()
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        imm.showSoftInput(binding.keyboardSink, InputMethodManager.SHOW_IMPLICIT)
    }

    private fun hideKeyboard() {
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        imm.hideSoftInputFromWindow(binding.keyboardSink.windowToken, 0)
        binding.keyboardSink.clearFocus()
    }

    private fun isKeyboardVisible(): Boolean {
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        return imm.isActive(binding.keyboardSink)
    }

    private fun wireToolBar() {
        binding.scrollButton.setOnClickListener {
            oneFingerScroll = !oneFingerScroll
            binding.scrollButton.setText(if (oneFingerScroll) R.string.tool_scroll_on else R.string.tool_scroll_off)
            scheduleTopBarHide()
        }
        binding.keyboardButton.setOnClickListener {
            if (binding.keyboardSink.hasFocus() && isKeyboardVisible()) {
                hideKeyboard()
            } else {
                showKeyboard()
            }
            scheduleTopBarHide()
        }
        binding.keyboardPickerButton.setOnClickListener {
            // Android has no direct "switch keyboard" API on all versions, so
            // show the system input-method picker. This is what lets the user
            // choose a normal keyboard instead of the limited secure one.
            try {
                val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
                imm.showInputMethodPicker()
            } catch (e: Exception) {
                binding.overlayStatus.text = "No keyboard picker available"
            }
            scheduleTopBarHide()
        }

        // The ball both toggles the toolbar (tap) and can be dragged anywhere
        // (drag), so it never has to sit on top of content the user cares about.
        wireMenuBall()

        showTopBar()
    }

    /**
     * Makes the floating ball draggable within the screen and tappable to toggle
     * the toolbar. A drag is distinguished from a tap by distance moved, so the
     * ball never both moves and toggles from one gesture.
     */
    private fun wireMenuBall() {
        val ball = binding.menuBall
        var downX = 0f
        var downY = 0f
        var startX = 0f
        var startY = 0f
        var dragging = false

        ball.setOnTouchListener { v, event ->
            when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> {
                    downX = event.rawX
                    downY = event.rawY
                    startX = v.x
                    startY = v.y
                    dragging = false
                    true
                }
                MotionEvent.ACTION_MOVE -> {
                    val dx = event.rawX - downX
                    val dy = event.rawY - downY
                    if (!dragging && Math.hypot(dx.toDouble(), dy.toDouble()) > BALL_DRAG_SLOP_PX) {
                        dragging = true
                    }
                    if (dragging) {
                        moveBallTo(v, startX + dx, startY + dy)
                    }
                    true
                }
                MotionEvent.ACTION_UP -> {
                    if (dragging) {
                        // Keep the resulting position; do not also toggle.
                        persistBallPosition(v)
                    } else {
                        toggleTopBar()
                    }
                    true
                }
                MotionEvent.ACTION_CANCEL -> true
                else -> false
            }
        }
    }

    /** Moves the ball, clamped so it can never be dragged off-screen. */
    private fun moveBallTo(ball: View, x: Float, y: Float) {
        val parentW = binding.root.width
        val parentH = binding.root.height
        if (parentW == 0 || parentH == 0) return
        val clampedX = x.coerceIn(0f, (parentW - ball.width).toFloat())
        val clampedY = y.coerceIn(0f, (parentH - ball.height).toFloat())
        ball.x = clampedX
        ball.y = clampedY
    }

    private fun persistBallPosition(ball: View) {
        // Remember where the user parked it so it stays out of the way next time.
        getSharedPreferences("tabscreen", MODE_PRIVATE).edit()
            .putFloat(PREF_BALL_X, ball.x)
            .putFloat(PREF_BALL_Y, ball.y)
            .apply()
    }

    private fun restoreBallPosition() {
        val ball = binding.menuBall
        val prefs = getSharedPreferences("tabscreen", MODE_PRIVATE)
        if (!prefs.contains(PREF_BALL_X)) return
        // Post so the parent has measured before we clamp against its size.
        ball.post {
            if (isFinishing || binding.root.width == 0) return@post
            moveBallTo(ball, prefs.getFloat(PREF_BALL_X, ball.x), prefs.getFloat(PREF_BALL_Y, ball.y))
        }
    }

    private fun toggleTopBar() {
        if (binding.topBar.visibility == View.VISIBLE) hideTopBarNow() else showTopBar()
    }

    /** Slides the top bar back into view and restarts the idle timer. */
    private fun showTopBar() {
        val bar = binding.topBar
        bar.removeCallbacks(hideTopBar)
        bar.visibility = View.VISIBLE
        bar.animate().translationY(0f).alpha(1f).setDuration(BAR_ANIM_MS).start()
        scheduleTopBarHide()
    }

    /** Hides the bar after a period of inactivity. */
    private fun scheduleTopBarHide() {
        val bar = binding.topBar
        bar.removeCallbacks(hideTopBar)
        bar.postDelayed(hideTopBar, TOPBAR_HIDE_MS)
    }

    private val hideTopBar = Runnable { hideTopBarNow() }

    private fun hideTopBarNow() {
        val bar = binding.topBar
        bar.removeCallbacks(hideTopBar)
        // Never hide the bar while the soft keyboard is open: the user is
        // interacting with it and needs the controls in reach.
        if (isKeyboardVisible()) { scheduleTopBarHide(); return }
        bar.animate().translationY(-(bar.height + BALL_EXTRA_HIDE_PX)).alpha(0f)
            .setDuration(BAR_ANIM_MS)
            .withEndAction { bar.visibility = View.INVISIBLE }
            .start()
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
        // Detach before closing so callbacks already posted to the main thread
        // cannot touch views of a destroyed activity.
        client?.setListener(null)
        // Say goodbye explicitly so the host frees our connection immediately
        // instead of holding a half-open socket that the next connect has to
        // displace.
        client?.disconnect("Tablet closed the viewer")
        client = null
        // The session is over: release the SSH tunnel (no-op for LAN mode).
        if (keepTunnel) TunnelHolder.release()
    }

    companion object {
        const val EXTRA_HOST = "host"
        const val EXTRA_PORT = "port"
        /** True when the connection runs over a tunnel this activity owns. */
        const val EXTRA_KEEP_TUNNEL = "keep_tunnel"
        private const val BUTTON_LEFT = 1
        /** One Windows wheel notch. Windows expects multiples of 120. */
        private const val SCROLL_NOTCH = 120f
        /** Finger travel (px) that produces one wheel notch on a two-finger swipe. */
        private const val TWO_FINGER_SCROLL_PIXELS_PER_NOTCH = 24f
        /** Finger travel (px) that produces one wheel notch in one-finger scroll mode. */
        private const val ONE_FINGER_SCROLL_PIXELS_PER_NOTCH = 20f
        private const val MOVE_THROTTLE_MS = 16L
        /** How long the top bar stays visible when idle. */
        private const val TOPBAR_HIDE_MS = 4000L
        /** Slide animation duration for showing/hiding the top bar. */
        private const val BAR_ANIM_MS = 180L
        /** Distance (px) the ball must move before a press counts as a drag, not a tap. */
        private const val BALL_DRAG_SLOP_PX = 12.0
        /** Extra slide distance so the bar fully clears the top edge when hiding. */
        private const val BALL_EXTRA_HIDE_PX = 24f
        private const val PREF_BALL_X = "ball_x"
        private const val PREF_BALL_Y = "ball_y"
        /** How long the "host stopped" message stays up before leaving the screen. */
        private const val RETURN_TO_CONNECT_DELAY_MS = 1200L
        /** Flush the local keyboard buffer once it grows past this many characters. */
        private const val KEY_BUFFER_LIMIT = 200
        /** Windows VK_BACK. */
        private const val KEY_BACKSPACE = 0x08
    }
}
