package com.pocketdrive.mobile.gallery

import android.content.Context
import android.content.res.Configuration
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.net.Uri
import android.os.CancellationSignal
import android.util.LruCache
import android.util.Size
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.FrameLayout
import android.widget.ImageView
import android.widget.TextView
import androidx.recyclerview.widget.RecyclerView
import java.io.Closeable
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.time.format.FormatStyle
import java.util.Locale
import java.util.concurrent.Callable
import java.util.concurrent.FutureTask
import java.util.concurrent.LinkedBlockingDeque
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import kotlin.math.roundToInt

internal class GalleryColors(context: Context) {
    val dark = (context.resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK) ==
        Configuration.UI_MODE_NIGHT_YES
    val surface = Color.parseColor(if (dark) "#141619" else "#FAFAF8")
    val card = Color.parseColor(if (dark) "#202328" else "#FFFFFF")
    val inset = Color.parseColor(if (dark) "#272C31" else "#EDF1EE")
    val text = Color.parseColor(if (dark) "#F3F5F6" else "#202724")
    val secondary = Color.parseColor(if (dark) "#ACB6BD" else "#52605B")
    val accent = Color.parseColor(if (dark) "#9BD4BB" else "#216447")
    val selected = Color.parseColor(if (dark) "#214634" else "#DBEFE3")
    val line = Color.parseColor(if (dark) "#373B41" else "#DCE4DE")
}

internal fun Context.dp(value: Int): Int =
    (resources.displayMetrics.density * value).roundToInt()

internal fun rounded(color: Int, radius: Int): GradientDrawable =
    GradientDrawable().apply { setColor(color); cornerRadius = radius.toFloat() }

internal fun backupLabel(state: String): String = when (state) {
    "backed_up" -> "Backed up"
    "backed_up_offline" -> "Backed up (drive offline)"
    "missing_on_destination" -> "Missing on disk"
    "not_backed_up" -> "Not backed up"
    "queued" -> "Queued"
    "backing_up" -> "Backing up"
    "verifying" -> "Verifying"
    "waiting_for_network" -> "Waiting for Wi-Fi"
    "waiting_for_server" -> "Waiting for PC"
    "retrying" -> "Retrying"
    "paused" -> "Paused"
    "failed" -> "Failed"
    "modified" -> "Modified"
    else -> "Unknown"
}

internal class Thumbnails(context: Context) : Closeable {
    private val resolver = context.applicationContext.contentResolver
    private data class Key(val uri: Uri, val generation: Long, val modified: Long, val size: Int)
    private val cache = object : LruCache<Key, Bitmap>(18 * 1024 * 1024) {
        override fun sizeOf(key: Key, value: Bitmap): Int = value.allocationByteCount
    }
    private val pending = LinkedBlockingDeque<Runnable>()
    private val workers = ThreadPoolExecutor(3, 3, 0, TimeUnit.SECONDS, pending)

    // Main-thread-only. Detaching a view cancels both the queued task and provider request.
    fun load(image: ImageView, media: LocalMedia, size: Int) {
        clear(image)
        val key = Key(media.uri, media.generation, media.modifiedAt, size)
        cache.get(key)?.let { image.setImageBitmap(it); return }
        val signal = CancellationSignal()
        val request = FutureTask(Callable {
            val bitmap = try {
                resolver.loadThumbnail(media.uri, Size(size, size), signal)
            } catch (_: RuntimeException) {
                null
            } catch (_: java.io.IOException) {
                null
            }
            bitmap?.let {
                if (!signal.isCanceled) cache.put(key, it)
                image.post {
                    if ((image.tag as? ThumbnailRequest)?.signal === signal && !signal.isCanceled) {
                        image.setImageBitmap(it)
                    }
                }
            }
        })
        image.tag = ThumbnailRequest(signal, request)
        workers.execute(request)
    }

    fun clear(image: ImageView) {
        (image.tag as? ThumbnailRequest)?.let {
            it.signal.cancel()
            it.future.cancel(false)
            workers.remove(it.future)
        }
        image.tag = null
        image.setImageDrawable(null)
    }

    override fun close() {
        workers.shutdownNow()
        cache.evictAll()
    }

    private data class ThumbnailRequest(val signal: CancellationSignal, val future: FutureTask<*>)
}

internal class GalleryGrid(
    private val context: Context,
    private val colors: GalleryColors,
    private val thumbnails: Thumbnails,
    private val status: (LocalMedia) -> String,
    private val isSelected: (String) -> Boolean,
    private val open: (LocalMedia) -> Unit,
    private val select: (LocalMedia) -> Unit,
) : RecyclerView.Adapter<RecyclerView.ViewHolder>() {
    private val locale: Locale get() = context.resources.configuration.locales[0]
    private val zone = ZoneId.systemDefault()
    private var entries = emptyList<Entry>()
    private var shown = emptyList<LocalMedia>()
    private var cellPixels = context.dp(108)
    private sealed interface Entry {
        data class Day(val title: String) : Entry
        data class Picture(val media: LocalMedia) : Entry
    }

    fun show(items: List<LocalMedia>, cellSize: Int) {
        if (cellPixels == cellSize && (shown === items || shown == items)) {
            refreshBadges()
            return
        }
        shown = items
        cellPixels = cellSize
        val format = DateTimeFormatter.ofLocalizedDate(FormatStyle.FULL).withLocale(locale)
        entries = buildList {
            var previous: LocalDate? = null
            items.forEachIndexed { index, media ->
                val day = media.capturedAt.takeIf { it > 0 }?.let {
                    Instant.ofEpochMilli(it).atZone(zone).toLocalDate()
                }
                if (index == 0 || day != previous) add(Entry.Day(day?.format(format) ?: "Unknown date"))
                add(Entry.Picture(media))
                previous = day
            }
        }
        notifyDataSetChanged()
    }

    fun refreshBadges() = notifyItemRangeChanged(0, itemCount, "badges")

    fun isHeading(position: Int): Boolean = entries.getOrNull(position) is Entry.Day
    override fun getItemCount(): Int = entries.size
    override fun getItemViewType(position: Int): Int = if (isHeading(position)) 0 else 1

    override fun onCreateViewHolder(parent: ViewGroup, viewType: Int): RecyclerView.ViewHolder {
        if (viewType == 1) return PictureHolder()
        return DayHolder(TextView(context).apply {
            setPadding(context.dp(14), context.dp(13), context.dp(14), context.dp(9))
            setTextColor(colors.text)
            textSize = 15f
            typeface = Typeface.DEFAULT_BOLD
            isAccessibilityHeading = true
            layoutParams = RecyclerView.LayoutParams(-1, -2)
        })
    }

    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int) {
        when (val entry = entries[position]) {
            is Entry.Day -> (holder as DayHolder).text.text = entry.title.replaceFirstChar {
                if (it.isLowerCase()) it.titlecase(locale) else it.toString()
            }
            is Entry.Picture -> (holder as PictureHolder).bind(entry.media)
        }
    }

    override fun onBindViewHolder(holder: RecyclerView.ViewHolder, position: Int, payloads: MutableList<Any>) {
        val media = (entries[position] as? Entry.Picture)?.media
        if (holder is PictureHolder && media != null && payloads.isNotEmpty()) holder.bindBadge(media)
        else if (payloads.isEmpty()) onBindViewHolder(holder, position)
    }

    override fun onViewRecycled(holder: RecyclerView.ViewHolder) {
        if (holder is PictureHolder) thumbnails.clear(holder.image)
        super.onViewRecycled(holder)
    }

    private class DayHolder(val text: TextView) : RecyclerView.ViewHolder(text)

    private inner class PictureHolder : RecyclerView.ViewHolder(FrameLayout(context)) {
        private val tile = itemView as FrameLayout
        val image = ImageView(context).apply {
            scaleType = ImageView.ScaleType.CENTER_CROP
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        }
        private val badge = overlay(Gravity.TOP or Gravity.END, 23)
        private val checked = overlay(Gravity.TOP or Gravity.START, 23).apply {
            text = "✓"
            background = rounded(Color.rgb(30, 97, 63), context.dp(12))
        }
        private val length = overlay(Gravity.BOTTOM or Gravity.END, -2)
        private val selectionShade = View(context).apply { setBackgroundColor(0x55377e54) }

        init {
            tile.addView(image, 0, FrameLayout.LayoutParams(-1, -1))
            tile.addView(selectionShade, 1, FrameLayout.LayoutParams(-1, -1))
            tile.setBackgroundColor(colors.inset)
            tile.isFocusable = true
            tile.isClickable = true
        }

        fun bind(media: LocalMedia) {
            tile.layoutParams = RecyclerView.LayoutParams(-1, cellPixels).apply {
                setMargins(context.dp(1), context.dp(1), context.dp(1), context.dp(1))
            }
            length.visibility = if (media.isVideo) View.VISIBLE else View.GONE
            length.text = durationLabel(media.duration)
            bindBadge(media)
            tile.setOnClickListener { open(media) }
            tile.setOnLongClickListener { select(media); true }
            thumbnails.load(image, media, cellPixels.coerceIn(context.dp(96), context.dp(280)))
        }

        fun bindBadge(media: LocalMedia) {
            val selected = isSelected(media.key)
            checked.visibility = if (selected) View.VISIBLE else View.GONE
            selectionShade.visibility = checked.visibility
            val state = status(media)
            val color = when (state) {
                "backed_up" -> Color.rgb(26, 105, 59)
                "backed_up_offline" -> Color.rgb(161, 79, 16)
                "backing_up", "verifying" -> Color.rgb(27, 92, 160)
                "waiting_for_network", "waiting_for_server", "retrying", "paused" -> Color.rgb(161, 79, 16)
                "failed", "missing_on_destination" -> Color.rgb(163, 34, 39)
                "modified" -> Color.rgb(161, 79, 16)
                else -> Color.rgb(66, 74, 81)
            }
            badge.text = when (state) {
                "backed_up" -> "✓"
                "backed_up_offline" -> "◈"
                "missing_on_destination" -> "⚠"
                "not_backed_up" -> "↑"
                "queued" -> "…"
                "backing_up", "retrying" -> "↻"
                "verifying" -> "◎"
                "waiting_for_network", "waiting_for_server" -> "⋯"
                "paused" -> "⏸"
                "failed" -> "!"
                "modified" -> "Δ"
                else -> "?"
            }
            badge.background = rounded(color, context.dp(12))
            tile.contentDescription = listOfNotNull(
                media.name, length.text.takeIf { media.isVideo }, backupLabel(state),
                "Selected".takeIf { selected },
            ).joinToString(", ")
        }

        private fun overlay(gravity: Int, width: Int): TextView = TextView(context).also { overlay ->
            overlay.gravity = Gravity.CENTER
            overlay.textSize = 12f
            overlay.typeface = Typeface.DEFAULT_BOLD
            overlay.setTextColor(Color.WHITE)
            overlay.importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            overlay.background = rounded(0xCC202523.toInt(), context.dp(8))
            if (width < 0) overlay.setPadding(context.dp(7), 0, context.dp(7), 0)
            tile.addView(overlay, FrameLayout.LayoutParams(
                if (width < 0) width else context.dp(width), context.dp(23), gravity,
            ).apply { setMargins(context.dp(6), context.dp(6), context.dp(6), context.dp(6)) })
        }
    }
}

private fun durationLabel(duration: Long): String {
    val seconds = duration.coerceAtLeast(0) / 1000
    return if (seconds >= 3600) "%d:%02d:%02d".format(seconds / 3600, seconds / 60 % 60, seconds % 60)
    else "%d:%02d".format(seconds / 60, seconds % 60)
}
