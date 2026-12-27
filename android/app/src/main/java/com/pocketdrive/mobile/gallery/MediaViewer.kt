package com.pocketdrive.mobile.gallery

import android.app.Activity
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.ImageDecoder
import android.graphics.Matrix
import android.text.TextUtils
import android.text.format.Formatter
import android.view.GestureDetector
import android.view.Gravity
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.MediaController
import android.widget.TextView
import android.widget.VideoView
import java.io.Closeable
import java.text.DateFormat
import java.util.Date
import java.util.concurrent.Executors
import java.util.concurrent.Future
import kotlin.math.abs
import kotlin.math.min

internal class MediaViewer(
    private val activity: Activity,
    private val media: List<LocalMedia>,
    startAt: Int,
    private val status: (LocalMedia) -> String,
    private val details: (String) -> String,
    private val canBackup: () -> Boolean,
    private val canDeleteBackup: (LocalMedia) -> Boolean,
    private val backup: (LocalMedia) -> Unit,
    private val deleteBackup: (LocalMedia) -> Unit,
    private val share: (LocalMedia) -> Unit,
    private val deleteLocal: (LocalMedia) -> Unit,
    private val exit: () -> Unit,
) : Closeable {
    private val worker = Executors.newSingleThreadExecutor()
    private var decodeTask: Future<*>? = null
    private var index = startAt
    private var video: VideoView? = null
    private var controls: MediaController? = null
    private var shown = true
    private var infoOpen = false
    private val title = label(19f).apply {
        maxLines = 2
        ellipsize = TextUtils.TruncateAt.END
    }
    private val subtitle = label(13f)
    private val information = label(14f).apply { setPadding(activity.dp(14), 0, activity.dp(14), activity.dp(10)) }
    private val frame = FrameLayout(activity)
    private val previous = button("‹") { navigate(-1) }.apply { contentDescription = "Previous media" }
    private val next = button("›") { navigate(1) }.apply { contentDescription = "Next media" }
    private val current: LocalMedia get() = media[index]
    val mediaKey: String get() = current.key
    private val backupAction = button("Back Up") { backup(current) }
    private val deleteBackupAction = button("Del. Backup") { deleteBackup(current) }

    val view = LinearLayout(activity).apply {
        orientation = LinearLayout.VERTICAL
        setBackgroundColor(Color.BLACK)
        val header = LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(button("‹") { exit() }.apply { contentDescription = "Close viewer" })
            addView(LinearLayout(activity).apply {
                orientation = LinearLayout.VERTICAL
                addView(title)
                addView(subtitle)
            }, LinearLayout.LayoutParams(0, -2, 1f))
            addView(previous)
            addView(next)
        }
        addView(header)
        addView(frame, LinearLayout.LayoutParams(-1, 0, 1f))
        addView(information)
        addView(LinearLayout(activity).apply {
            addView(backupAction, LinearLayout.LayoutParams(0, activity.dp(50), 1f))
            addView(deleteBackupAction, LinearLayout.LayoutParams(0, activity.dp(50), 1f))
            addAction("Share") { share(current) }
            addAction("Info") { infoOpen = !infoOpen; updateDetails() }
            addAction("Del. Phone") { deleteLocal(current) }
        })
    }

    init { render() }

    fun updateDetails() {
        val item = current
        val date = item.capturedAt.takeIf { it > 0 }?.let { DateFormat.getDateTimeInstance().format(Date(it)) }
        val state = backupLabel(status(item))
        title.text = item.name
        subtitle.text = listOfNotNull(date, state).joinToString(" · ")
        backupAction.isEnabled = canBackup()
        backupAction.alpha = if (backupAction.isEnabled) 1f else 0.45f
        deleteBackupAction.isEnabled = canDeleteBackup(item)
        deleteBackupAction.alpha = if (deleteBackupAction.isEnabled) 1f else 0.45f
        deleteBackupAction.contentDescription = "Delete Windows backup copy only"
        information.visibility = if (infoOpen) View.VISIBLE else View.GONE
        information.text = listOfNotNull(
            date?.let { "Captured  $it" },
            "File size  ${Formatter.formatFileSize(activity, item.size)}",
            "Resolution  ${item.width} × ${item.height}".takeIf { item.width > 0 && item.height > 0 },
            "Album  ${item.album}",
            "Backup status  $state",
            details(item.key),
        ).joinToString("\n")
    }

    fun pause() {
        controls?.hide()
        video?.pause()
    }

    private fun navigate(delta: Int) {
        val target = index + delta
        if (target in media.indices) {
            index = target
            render()
        }
    }

    private fun render() {
        decodeTask?.cancel(true)
        stopVideo()
        frame.removeAllViews()
        previous.isEnabled = index > 0
        next.isEnabled = index < media.lastIndex
        updateDetails()
        val item = current
        if (item.isVideo) {
            val player = VideoView(activity)
            val controller = MediaController(activity)
            player.setMediaController(controller)
            controller.setAnchorView(player)
            frame.addView(player, FrameLayout.LayoutParams(-1, -1, Gravity.CENTER))
            video = player
            controls = controller
            player.setOnPreparedListener {
                if (video === player && player.isAttachedToWindow && activity.hasWindowFocus()) controller.show(2500)
            }
            player.setOnErrorListener { _, _, _ ->
                if (video === player) {
                    controls?.hide()
                    frame.addView(label(15f).apply { text = "This video is unavailable." },
                        FrameLayout.LayoutParams(-2, -2, Gravity.CENTER))
                }
                true
            }
            player.setVideoURI(item.uri)
            return
        }
        val image = ZoomPhotoView(activity).apply {
            onNavigate = ::navigate
            contentDescription = item.name
        }
        frame.addView(image, FrameLayout.LayoutParams(-1, -1))
        val screen = activity.resources.displayMetrics
        val maxSide = (maxOf(screen.widthPixels, screen.heightPixels) * 2).coerceAtMost(2560)
        decodeTask = worker.submit {
            val bitmap = runCatching {
                ImageDecoder.decodeBitmap(ImageDecoder.createSource(activity.contentResolver, item.uri)) { decoder, info, _ ->
                    val width = info.size.width
                    val height = info.size.height
                    val ratio = min(1f, maxSide.toFloat() / maxOf(width, height))
                    decoder.setTargetSize((width * ratio).toInt().coerceAtLeast(1), (height * ratio).toInt().coerceAtLeast(1))
                }
            }.getOrNull()
            if (!Thread.currentThread().isInterrupted) activity.runOnUiThread {
                if (shown && image.parent === frame) {
                    if (bitmap != null) image.show(bitmap)
                    else frame.addView(label(15f).apply { text = "This photo is unavailable." },
                        FrameLayout.LayoutParams(-2, -2, Gravity.CENTER))
                }
            }
        }
    }

    private fun LinearLayout.addAction(text: String, click: () -> Unit) {
        addView(button(text, click), LinearLayout.LayoutParams(0, activity.dp(50), 1f))
    }

    private fun label(size: Float) = TextView(activity).apply {
        setTextColor(Color.WHITE)
        textSize = size
    }

    private fun button(value: String, click: () -> Unit) = label(15f).apply {
        text = value
        gravity = Gravity.CENTER
        minWidth = activity.dp(48)
        minHeight = activity.dp(48)
        isFocusable = true
        setOnClickListener { click() }
    }

    override fun close() {
        shown = false
        stopVideo()
        decodeTask?.cancel(true)
        worker.shutdownNow()
    }

    private fun stopVideo() {
        controls?.hide()
        controls = null
        video?.stopPlayback()
        video = null
    }
}

private class ZoomPhotoView(context: Context) : ImageView(context) {
    var onNavigate: (Int) -> Unit = {}
    private var zoom = 1f
    private var left = 0f
    private var top = 0f
    private var imageWidth = 0
    private var imageHeight = 0
    private val matrix = Matrix()
    private val pinch = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(detector: ScaleGestureDetector): Boolean {
            scaleAt(detector.scaleFactor, detector.focusX, detector.focusY)
            return true
        }
    })
    private val gesture = GestureDetector(context, object : GestureDetector.SimpleOnGestureListener() {
        override fun onDown(event: MotionEvent): Boolean = true

        override fun onSingleTapUp(event: MotionEvent): Boolean = performClick()

        override fun onDoubleTap(event: MotionEvent): Boolean {
            scaleAt(if (zoom > 1f) 1f / zoom else 2.5f, event.x, event.y)
            return true
        }

        override fun onScroll(start: MotionEvent?, end: MotionEvent, dx: Float, dy: Float): Boolean {
            if (pinch.isInProgress || zoom <= 1f) return false
            left -= dx
            top -= dy
            applyTransform()
            return true
        }

        override fun onFling(start: MotionEvent?, end: MotionEvent, velocityX: Float, velocityY: Float): Boolean {
            if (start == null || zoom > 1f || pinch.isInProgress ||
                abs(start.x - end.x) < context.dp(64) || abs(velocityX) < abs(velocityY)) return false
            onNavigate(if (end.x < start.x) 1 else -1)
            return true
        }
    })

    init { scaleType = ScaleType.MATRIX }

    fun show(bitmap: Bitmap) {
        imageWidth = bitmap.width
        imageHeight = bitmap.height
        setImageBitmap(bitmap)
        applyTransform()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        applyTransform()
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        pinch.onTouchEvent(event)
        gesture.onTouchEvent(event)
        return true
    }

    override fun performClick(): Boolean = super.performClick()

    private fun scaleAt(factor: Float, x: Float, y: Float) {
        val newZoom = (zoom * factor).coerceIn(1f, 5f)
        val ratio = newZoom / zoom
        left = x - (x - left) * ratio
        top = y - (y - top) * ratio
        zoom = newZoom
        applyTransform()
    }

    private fun applyTransform() {
        if (width == 0 || height == 0 || imageWidth == 0 || imageHeight == 0) return
        val scale = min(width.toFloat() / imageWidth, height.toFloat() / imageHeight) * zoom
        val scaledWidth = imageWidth * scale
        val scaledHeight = imageHeight * scale
        left = if (scaledWidth < width) (width - scaledWidth) / 2 else left.coerceIn(width - scaledWidth, 0f)
        top = if (scaledHeight < height) (height - scaledHeight) / 2 else top.coerceIn(height - scaledHeight, 0f)
        matrix.setScale(scale, scale)
        matrix.postTranslate(left, top)
        imageMatrix = matrix
    }
}
