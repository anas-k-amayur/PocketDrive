package com.pocketdrive.mobile.gallery

import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.ImageDecoder
import android.graphics.Matrix
import android.graphics.Typeface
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
import android.widget.ScrollView
import android.widget.TextView
import android.widget.VideoView
import com.pocketdrive.mobile.R
import java.io.Closeable
import java.text.DateFormat
import java.util.Date
import java.util.concurrent.Executors
import java.util.concurrent.Future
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
    private val title = label(16f).apply {
        maxLines = 1
        ellipsize = TextUtils.TruncateAt.MIDDLE
        typeface = Typeface.DEFAULT_BOLD
    }
    private val subtitle = label(12f).apply { setTextColor(0xFFC4C7DE.toInt()) }
    private val information = label(14f).apply { setPadding(activity.dp(16), 0, activity.dp(16), activity.dp(12)) }
    private val detailPanel = ScrollView(activity).apply { addView(information) }
    private var photo: ZoomPhotoView? = null
    private val frame = SwipeFrame(
        activity,
        canSwipe = { photo?.zoomed != true },
        canNavigate = { index + it in media.indices },
        navigate = ::navigate,
        dismiss = exit,
    )
    private val previous = iconButton(R.drawable.ic_previous, "Previous media") { navigate(-1) }
    private val next = iconButton(R.drawable.ic_next, "Next media") { navigate(1) }
    private val current: LocalMedia get() = media[index]
    val mediaKey: String get() = current.key
    private val backupAction = button(R.drawable.ic_backup, "Back up") { backup(current) }

    val view = LinearLayout(activity).apply {
        orientation = LinearLayout.VERTICAL
        setBackgroundColor(Color.BLACK)
        addView(LinearLayout(activity).apply {
            gravity = Gravity.CENTER_VERTICAL
            setBackgroundColor(0xFF10121C.toInt())
            setPadding(0, activity.dp(6), 0, activity.dp(6))
            addView(iconButton(R.drawable.ic_close, "Close viewer", click = exit))
            addView(LinearLayout(activity).apply {
                orientation = LinearLayout.VERTICAL
                addView(title)
                addView(subtitle)
            }, LinearLayout.LayoutParams(0, -2, 1f))
            addView(previous)
            addView(next)
        })
        addView(frame, LinearLayout.LayoutParams(-1, 0, 1f))
        addView(detailPanel, LinearLayout.LayoutParams(-1, 0, 0.65f))
        addView(LinearLayout(activity).apply {
            setBackgroundColor(0xFF10121C.toInt())
            setPadding(activity.dp(6), activity.dp(6), activity.dp(6), activity.dp(6))
            fun addAction(action: View) = addView(action, LinearLayout.LayoutParams(0, -2, 1f))
            addAction(backupAction)
            addAction(button(R.drawable.ic_share, "Share") { share(current) })
            addAction(button(R.drawable.ic_info, "Info") { infoOpen = !infoOpen; updateDetails() })
            addAction(button(R.drawable.ic_delete, "Delete") { chooseCopy() })
        })
    }

    private fun chooseCopy() {
        val item = current
        val choices = if (canDeleteBackup(item)) arrayOf("Delete from phone", "Delete Windows backup")
            else arrayOf("Delete from phone")
        AlertDialog.Builder(activity).setTitle("Which copy?")
            .setItems(choices) { _, choice ->
                if (choice == 0) deleteLocal(item) else if (canDeleteBackup(item)) deleteBackup(item)
            }
            .setNegativeButton(android.R.string.cancel, null).show()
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
        detailPanel.visibility = if (infoOpen) View.VISIBLE else View.GONE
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
            detailPanel.scrollTo(0, 0)
            render()
            frame.enter(delta)
        }
    }

    private fun render() {
        decodeTask?.cancel(true)
        stopVideo()
        photo = null
        frame.removeAllViews()
        previous.isEnabled = index > 0
        next.isEnabled = index < media.lastIndex
        previous.alpha = if (previous.isEnabled) 1f else 0.35f
        next.alpha = if (next.isEnabled) 1f else 0.35f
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
            contentDescription = item.name
        }
        photo = image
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

    private fun label(size: Float) = TextView(activity).apply {
        setTextColor(Color.WHITE)
        textSize = size
    }

    private fun iconButton(icon: Int, name: String, click: () -> Unit) = ImageView(activity).apply {
        contentDescription = name
        setImageResource(icon)
        scaleType = ImageView.ScaleType.CENTER
        minimumWidth = activity.dp(48)
        minimumHeight = activity.dp(48)
        background = ripple(Color.TRANSPARENT, activity.dp(24), Color.WHITE)
        isFocusable = true
        setOnClickListener { click() }
    }

    private fun button(icon: Int, name: String, click: () -> Unit) = label(12f).apply {
        text = name
        gravity = Gravity.CENTER
        setCompoundDrawablesWithIntrinsicBounds(0, icon, 0, 0)
        compoundDrawablePadding = activity.dp(4)
        background = ripple(Color.TRANSPARENT, activity.dp(20), Color.WHITE)
        setPadding(0, activity.dp(8), 0, activity.dp(8))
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
    val zoomed: Boolean get() = zoom > 1f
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
