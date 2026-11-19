package app.tabscreen.ui

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Rect
import android.graphics.RectF
import android.util.AttributeSet
import android.view.View

/**
 * Renders the streamed desktop aspect-fit inside the view (letterboxed, never
 * stretched) and draws a software cursor so navigation on the tablet matches the
 * remote pointer. Touch mapping is handled by the activity using [imageRect].
 */
class ScreenView @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
) : View(context, attrs) {

    private val framePaint = Paint(Paint.FILTER_BITMAP_FLAG or Paint.DITHER_FLAG)
    private val backgroundPaint = Paint().apply { color = Color.BLACK }
    private val cursorFill = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.WHITE
        style = Paint.Style.FILL
    }
    private val cursorOutline = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = Color.argb(220, 0, 0, 0)
        style = Paint.Style.STROKE
        strokeWidth = 2.5f
    }

    private var frame: Bitmap? = null
    private var frameAspect = 16f / 9f

    private val destRect = RectF()
    private val srcRect = Rect()

    /** Normalized (0..1) position of the remote cursor within the frame image. */
    private var cursorX = 0.5f
    private var cursorY = 0.5f

    /** Bounds of the actual image on screen (excludes letterbox bars). */
    val imageRect: RectF get() = destRect

    fun setFrame(bitmap: Bitmap) {
        if (bitmap.width > 0 && bitmap.height > 0) {
            frameAspect = bitmap.width.toFloat() / bitmap.height.toFloat()
        }
        frame = bitmap
        invalidate()
    }

    fun setCursor(normalizedX: Float, normalizedY: Float) {
        cursorX = normalizedX.coerceIn(0f, 1f)
        cursorY = normalizedY.coerceIn(0f, 1f)
        invalidate()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        computeDestRect(w, h)
    }

    private fun computeDestRect(w: Int, h: Int) {
        if (w == 0 || h == 0) return
        val viewAspect = w.toFloat() / h.toFloat()
        if (viewAspect > frameAspect) {
            // Pillarbox: full height, narrower width.
            val destW = h * frameAspect
            val left = (w - destW) / 2f
            destRect.set(left, 0f, left + destW, h.toFloat())
        } else {
            // Letterbox: full width, shorter height.
            val destH = w / frameAspect
            val top = (h - destH) / 2f
            destRect.set(0f, top, w.toFloat(), top + destH)
        }
    }

    override fun onDraw(canvas: Canvas) {
        canvas.drawRect(0f, 0f, width.toFloat(), height.toFloat(), backgroundPaint)

        val bmp = frame
        if (bmp != null && !bmp.isRecycled) {
            computeDestRect(width, height)
            srcRect.set(0, 0, bmp.width, bmp.height)
            canvas.drawBitmap(bmp, srcRect, destRect, framePaint)
            drawCursor(canvas)
        }
    }

    private fun drawCursor(canvas: Canvas) {
        // Draw a small arrow at the remote cursor's mapped position.
        val cx = destRect.left + cursorX * destRect.width()
        val cy = destRect.top + cursorY * destRect.height()
        val path = android.graphics.Path().apply {
            moveTo(cx, cy)
            lineTo(cx, cy + 16f)
            lineTo(cx + 4f, cy + 12f)
            lineTo(cx + 9f, cy + 19f)
            lineTo(cx + 12f, cy + 17f)
            lineTo(cx + 7f, cy + 10f)
            lineTo(cx + 14f, cy + 10f)
            close()
        }
        canvas.drawPath(path, cursorFill)
        canvas.drawPath(path, cursorOutline)
    }
}
