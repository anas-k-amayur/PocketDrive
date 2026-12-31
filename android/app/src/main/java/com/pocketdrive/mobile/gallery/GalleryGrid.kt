package com.pocketdrive.mobile.gallery

import android.content.Context
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.Typeface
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
import com.pocketdrive.mobile.R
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
            setPadding(context.dp(12), context.dp(16), context.dp(12), context.dp(8))
            setTextColor(colors.text)
            textSize = 15f
            typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)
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
        private val badge = icon(Gravity.END)
        private val checked = icon(Gravity.START).apply {
            setImageResource(R.drawable.tile_selected)
            background = rounded(0xFF5046C7.toInt(), context.dp(12)).apply {
                setStroke(context.dp(2), Color.WHITE)
            }
        }
        private val length = TextView(context).apply {
            textSize = 11f
            setTextColor(Color.WHITE)
            gravity = Gravity.CENTER
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            background = rounded(0xBB131525.toInt(), context.dp(10))
            setCompoundDrawablesWithIntrinsicBounds(R.drawable.tile_play, 0, 0, 0)
            setPadding(context.dp(3), 0, context.dp(6), 0)
            tile.addView(this, FrameLayout.LayoutParams(-2, context.dp(20), Gravity.BOTTOM or Gravity.END).apply {
                setMargins(0, 0, context.dp(4), context.dp(4))
            })
        }
        private val selectionShade = View(context).apply { setBackgroundColor(0x555046C7) }

        init {
            tile.addView(image, 0, FrameLayout.LayoutParams(-1, -1))
            tile.addView(selectionShade, 1, FrameLayout.LayoutParams(-1, -1))
            tile.background = rounded(colors.inset, context.dp(10))
            tile.clipToOutline = true
            tile.foreground = ripple(Color.TRANSPARENT, context.dp(10), Color.WHITE)
            tile.isFocusable = true
            tile.isClickable = true
        }

        fun bind(media: LocalMedia) {
            tile.layoutParams = RecyclerView.LayoutParams(-1, cellPixels).apply {
                setMargins(context.dp(2), context.dp(2), context.dp(2), context.dp(2))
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
                else -> 0xAA111426.toInt()
            }
            badge.setImageResource(when (state) {
                "backed_up" -> R.drawable.tile_backed_up
                "backed_up_offline" -> R.drawable.tile_offline
                "missing_on_destination" -> R.drawable.tile_missing
                "not_backed_up" -> R.drawable.tile_upload
                "queued" -> R.drawable.tile_queued
                "backing_up", "retrying" -> R.drawable.tile_sync
                "verifying" -> R.drawable.tile_verify
                "waiting_for_network", "waiting_for_server" -> R.drawable.tile_wait
                "paused" -> R.drawable.tile_paused
                "failed" -> R.drawable.tile_failed
                "modified" -> R.drawable.tile_modified
                else -> R.drawable.tile_unknown
            })
            badge.background = rounded(color, context.dp(11))
            tile.isSelected = selected
            tile.contentDescription = listOfNotNull(
                media.name, length.text.takeIf { media.isVideo }, backupLabel(state),
                "Selected".takeIf { selected },
            ).joinToString(", ")
        }

        private fun icon(side: Int) = ImageView(context).apply {
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            scaleType = ImageView.ScaleType.CENTER
            tile.addView(this, FrameLayout.LayoutParams(context.dp(22), context.dp(22), Gravity.TOP or side).apply {
                setMargins(context.dp(5), context.dp(5), context.dp(5), 0)
            })
        }
    }
}

private fun durationLabel(duration: Long): String {
    val seconds = duration.coerceAtLeast(0) / 1000
    return if (seconds >= 3600) "%d:%02d:%02d".format(seconds / 3600, seconds / 60 % 60, seconds % 60)
    else "%d:%02d".format(seconds / 60, seconds % 60)
}
