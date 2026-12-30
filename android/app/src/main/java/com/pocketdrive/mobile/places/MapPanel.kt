package com.pocketdrive.mobile.places

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.graphics.Bitmap
import android.os.*
import android.util.Size
import android.view.*
import android.widget.*
import com.pocketdrive.mobile.BackupPanel
import com.pocketdrive.mobile.R
import com.pocketdrive.mobile.gallery.*
import java.util.concurrent.Executors
import java.util.concurrent.Future
import java.time.*
import java.text.DateFormat
import java.util.Date

internal class MapPanel(
    a: Activity, val panel: BackupPanel, val local: (String) -> LocalMedia?,
    val viewLocal: (LocalMedia) -> Unit, val settings: () -> Unit, val scan: () -> Unit, val open: () -> Unit
) : MapControls(a) {
    val map = AtlasView(a)
    val prefs = Places.prefs(a)
    private val changes = android.content.SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
        if (key=="scope_version") { resetScope(); filter=PlaceFilter(); refresh() }
        if (key=="result_version") { cached = null; refresh() }
    }
    init { prefs.registerOnSharedPreferenceChangeListener(changes) }
    val packages = MapPackages(a, panel) { region ->
        map.tiles = emptyList()
        map.invalidate()
        attribution.text = s(R.string.map_earth)
        if (region != null) {
            open()
            map.post {
                map.fit(region.bounds)
                val level = map.zoom.coerceIn(region.min.toDouble(),region.max.toDouble())
                if (level != map.zoom) map.zoomBy(level-map.zoom)
            }
        }
        refresh()
    }
    val ui = Handler(Looper.getMainLooper())
    val jobs = Executors.newSingleThreadExecutor()
    val thumbnails = Executors.newFixedThreadPool(2)
    private val viewport = Executors.newSingleThreadExecutor()
    private val status = label("")
    private val attribution = label("").apply { textSize = 11f }
    private var attached = false
    private var active = false
    @Volatile private var generation = 0
    private data class Summary(val filter: PlaceFilter, val total: Int, val stats: IndexStats, val time: Long)
    private var cached: Summary? = null
    private val catalog = MediaCatalog(a)
    private var session = panel.mapSession
    private var query: Future<*>? = null
    private var signal = CancellationSignal()
    var filter = PlaceFilter()
    var drawLine = false
    var picked: Point? = null
    @Volatile var scope = 0
    var pendingEdit: PlaceFilter? = null
    val index get() = prefs.getBoolean("indexing", false)
    fun date(time: Long) = if (time <= 0) s(R.string.map_unknown_date) else DateFormat.getDateInstance().format(Date(time))
    fun Point.display() = "%.5f, %.5f".format(java.util.Locale.ROOT,lat,lon)
    fun <T> work(block: Places.() -> T, done: (T) -> Unit) {
        val expected = scope
        val current = panel.mapSession
        jobs.submit {
            val result = runCatching { Places(a,panel.mapStore,current).block() }
            ui.post {
                if (active && expected == scope && current?.trusted == panel.mapSession?.trusted)
                    result.onSuccess(done).onFailure { note(s(R.string.map_failed)) }
            }
        }
    }
    fun update(block: Places.() -> Unit) = work(block) { cached=null; refresh(); note(s(R.string.map_updated)) }
    fun attach(parent: FrameLayout) {
        attached = true
        val page = column()
        val controls = row(
            action(s(R.string.map_base)) { packages.selectMap() },
            action(s(R.string.map_search)) { search() }, action(s(R.string.map_filters)) { filters() },
            action(s(R.string.map_browse)) { browse() }, action(s(R.string.map_photos)) { sheet(filter) },
            action(s(R.string.map_view)) { choose(s(R.string.map_tab),options(R.array.map_modes).toList()) {
                map.mode = it; refresh()
            } },
            action(s(R.string.map_fit)) { apply(filter) },
            action(s(R.string.map_area)) { map.selectArea = true; note(s(R.string.map_draw)) },
            action(s(R.string.map_viewport)) { sheet(filter.copy(bounds=map.bounds())) },
            action(s(R.string.map_reset)) { filter = PlaceFilter(); map.fit(Bounds()) },
            action(s(R.string.map_offline)) { packages.show() },
            action(s(R.string.map_privacy)) { privacy() }
        )
        page.addView(controls)
        status.setOnClickListener { privacy() }
        page.addView(status)
        val frame = FrameLayout(a)
        (map.parent as? ViewGroup)?.removeView(map)
        frame.addView(map)
        frame.addView(column().apply {
            addView(action("+") { map.zoomBy(1.0) })
            addView(action("−") { map.zoomBy(-1.0) })
        }, FrameLayout.LayoutParams(-2,-2,Gravity.END or Gravity.CENTER_VERTICAL))
        page.addView(frame,LinearLayout.LayoutParams(-1,0,1f))
        attribution.setOnClickListener { packages.show() }
        page.addView(attribution)
        parent.addView(page)
        map.changed = ::refresh
        map.select = { sheet(filter.copy(bounds=it.bounds)) }
        map.region = { sheet(filter.copy(bounds=it)) }
        map.pick = { p ->
            picked = p
            pendingEdit?.let { assign(it,p,""); pendingEdit = null } ?: save(SavedPlace(0,"",p))
        }
        if (!prefs.getBoolean("explained",false)) {
            prefs.edit().putBoolean("explained",true).apply()
            enable()
        }
        refresh()
    }
    fun saveState(out: Bundle) {
        out.putBundle("places.filter",MapState.save(filter,prefs.getLong("scope_version",0)))
        out.putInt("places.mode",map.mode)
    }
    fun restoreState(state: Bundle?) {
        if (state == null) return
        filter = MapState.load(state.getBundle("places.filter"),prefs.getLong("scope_version",0))
        map.mode = state.getInt("places.mode").coerceIn(0,2)
    }
    private fun resetScope() {
        cached = null
        scope++
        dismiss(); pendingEdit = null; picked = null
        signal.cancel(); query?.cancel(true)
        generation++
        map.markers = emptyList(); map.images = emptyMap(); map.sequence = emptyList()
        status.text = ""; map.invalidate()
    }
    fun detach() {
        if (attached) { map.persist(); resetScope(); attached = false }
        (status.parent as? ViewGroup)?.removeView(status)
        (attribution.parent as? ViewGroup)?.removeView(attribution)
    }
    fun pause() {
        active = false; map.persist(); resetScope()
    }
    fun resume() { active = true; connectionChanged(); refresh() }
    fun connectionChanged() {
        if (session?.trusted != panel.mapSession?.trusted) {
            session = panel.mapSession; resetScope(); filter = PlaceFilter(); refresh()
        } else if (session !== panel.mapSession) {
            session=panel.mapSession
            cached=null
            refresh()
        }
    }
    fun libraryChanged() {
        Places.refresh(a)
        if (attached) { resetScope(); refresh() }
    }
    fun close() {
        prefs.unregisterOnSharedPreferenceChangeListener(changes)
        active = false; resetScope(); packages.close()
        ui.removeCallbacksAndMessages(null)
        jobs.shutdownNow(); viewport.shutdownNow(); thumbnails.shutdownNow()
    }
    private val request = Runnable { load() }
    private val progress = Runnable { refresh() }
    fun refresh() {
        ui.removeCallbacks(request); ui.removeCallbacks(progress)
        if (!active || !attached) return
        generation++; signal.cancel(); query?.cancel(true)
        ui.postDelayed(request,150)
    }
    private fun load() {
        if (!active || !attached || map.width == 0) return
        map.persist()
        val id = generation
        val cancel = CancellationSignal()
        signal = cancel
        val all = filter
        val saved = cached?.takeIf { it.filter == all && SystemClock.elapsedRealtime()-it.time < 30000 }
        val region = all.copy(bounds=map.bounds())
        val z = map.zoom
        val mode = map.mode
        val keys = map.tileKeys()
        val line = drawLine && prefs.getBoolean("timeline",true)
        val current = panel.mapSession
        if (map.overview.isEmpty()) status.text = s(R.string.map_loading)
        query = viewport.submit {
            try {
                val world = World.countries(a)
                val detail = AtlasDetail.load(a,region.bounds,z,cancel)
                val regionalCredit = Boundaries.current(a).credit
                val data = Places(a,panel.mapStore,current,cancel)
                val clusters = data.markers(region,z,if (mode == 1) 24 else 74)
                val total = saved?.total ?: data.count(all)
                val stats = saved?.stats ?: data.stats()
                val sequence = if (line) data.photos(all.copy(oldestFirst=true),limit=500)
                    .filter { it.captured > 0 }.mapNotNull { it.point } else emptyList()
                val tiles = packages.tiles(keys,cancel)
                ui.post {
                    if (generation != id || !active || !attached) return@post
                    cached = saved ?: Summary(all,total,stats,SystemClock.elapsedRealtime())
                    map.overview = world; map.detail = detail; map.tiles = tiles.first; map.markers = clusters
                    map.images = emptyMap(); map.sequence = sequence
                    val count = clusters.sumOf { it.count }
                    status.text = when {
                        index && !Places.permitted(a) -> s(R.string.map_denied)
                        stats.pending > 0 && index -> s(R.string.map_indexing) + " · " + (stats.total-stats.pending) + "/" + stats.total
                        !index && total == 0 -> s(R.string.map_enable)
                        total == 0 && all == PlaceFilter() -> s(R.string.map_empty)
                        total == 0 -> s(R.string.map_no_results)
                        else -> a.getString(R.string.map_counts,count,total,all.activeCount()) + " · " +
                            if (mode == 2) s(R.string.map_legend) else s(R.string.map_badges)
                    }
                    attribution.text = listOfNotNull(if (line) s(R.string.map_sequence) else null,
                        s(R.string.map_earth),regionalCredit.ifEmpty { null },tiles.second.ifEmpty { null },
                        if (tiles.first.any { it.levels > 0 }) s(R.string.map_magnified) else null,
                        if (!packages.builtInOnly && tiles.first.size < keys.size) s(R.string.map_fallback) else null).joinToString(" · ")
                    map.invalidate()
                    if (index && stats.pending > 0) ui.postDelayed(progress,8000)
                    if (mode != 2) {
                        val pictures = mutableMapOf<Long,Bitmap>()
                        map.images = pictures
                        clusters.take(64).forEach { m ->
                            thumbnail(m.photo, { generation == id }) {
                                pictures[m.photo.id] = it; map.invalidate()
                            }
                        }
                    }
                }
            } catch (_: Exception) {
                ui.post { if (id == generation) status.text = s(R.string.map_failed) }
            }
        }
    }
    fun thumbnail(item: PlacePhoto, valid: () -> Boolean, show: (Bitmap) -> Unit) {
        val expected = scope
        thumbnails.submit {
            if (expected != scope || !valid()) return@submit
            val bmp = runCatching {
                val media = item.localKey?.let(catalog::find)
                if (media != null) a.contentResolver.loadThumbnail(media.uri, Size(112,112), null)
                else item.remote?.let { panel.mapCache.get(it.hash) }
            }.getOrNull() ?: return@submit
            ui.post { if (expected == scope && active && valid()) show(bmp) }
        }
    }
    fun apply(next: PlaceFilter, show: Boolean = false) {
        filter = next
        refresh()
        work({ extent(next) }) { bounds ->
            if (filter == next) {
                if (bounds != null) map.fit(bounds) else note(s(R.string.map_no_results))
                if (show) sheet(next)
            }
        }
    }
}
