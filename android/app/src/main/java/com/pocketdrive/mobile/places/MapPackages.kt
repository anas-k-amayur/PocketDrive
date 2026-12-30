package com.pocketdrive.mobile.places

import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.os.*
import android.widget.*
import com.pocketdrive.mobile.BackupPanel
import com.pocketdrive.mobile.R
import com.pocketdrive.mobile.transport.PocketDriveApi
import java.io.*
import java.text.DateFormat
import java.util.Date
import java.util.concurrent.Executors

internal class MapPackages(a: Activity, private val panel: BackupPanel, private val changed: (Region?) -> Unit) : MapControls(a) {
    private val store = RasterStore(a)
    private val worker = Executors.newSingleThreadExecutor()
    private val handler = Handler(Looper.getMainLooper())
    private val prefs = a.getSharedPreferences("map_files",0)
    private var update: File? = null
    private var export: Region? = null
    @Volatile private var stopped = false
    @Volatile private var busy = false
    @Volatile private var closed = false
    @Volatile private var transport: PocketDriveApi? = null
    fun close() {
        closed = true; stop(); dismiss(); worker.shutdownNow()
    }
    private fun stop() { stopped=true; transport?.close() }
    private fun running() { if (stopped || closed) throw InterruptedIOException() }
    fun tiles(keys: List<AtlasView.Key>, signal: CancellationSignal) = store.tiles(keys,signal)
    private fun <T> task(remote: Region? = null, block: ((Long)->Unit) -> T,
                         initial: Int = R.string.map_loading, progress: ((Long) -> String)? = null, done: (T)->Unit) {
        if (busy) { note(s(R.string.map_busy)); return }
        busy = true; stopped = false
        val message = label(s(initial))
        val dialog = AlertDialog.Builder(a).setTitle(s(R.string.map_offline)).setView(message)
            .setCancelable(false).setNegativeButton(android.R.string.cancel) { _, _ -> stop() }
            .apply { if (remote!=null) setNeutralButton(s(R.string.map_pause_map),null) }.present()
        var keep = false
        dialog.getButton(AlertDialog.BUTTON_NEUTRAL)?.setOnClickListener { keep=true; stop() }
        worker.submit {
            var last = 0L
            val result = runCatching {
                block { bytes ->
                    if (SystemClock.elapsedRealtime()-last>180) {
                        last = SystemClock.elapsedRealtime()
                        handler.post { message.text = progress?.invoke(bytes) ?: a.getString(R.string.map_transfer_bytes,bytes,remote?.size?.toString() ?: "…") }
                    }
                }
            }
            handler.post {
                transport = null; busy=false; dialog.dismiss()
                if (closed) return@post
                if (stopped) {
                    if (!keep && remote!=null) store.partial(remote).delete()
                    return@post
                }
                result.onSuccess(done).onFailure {
                    note(when (it) {
                        is LowStorage, is android.database.sqlite.SQLiteFullException -> s(R.string.map_low)
                        is OsmExtract.TooLarge -> s(R.string.map_osm_large)
                        is OsmExtract.NoFeatures -> s(R.string.map_osm_empty)
                        is DuplicateMap -> s(R.string.map_duplicate)
                        else -> s(R.string.map_damaged)
                    })
                }
            }
        }
    }
    val builtInOnly get() = store.selected == BaseMap.NaturalEarth

    fun selectMap() = show(true)

    fun show(select: Boolean = false) {
        task(block={
            store.resolve()
            Boundaries.current(a)
            store.list().also { files ->
                for (file in files) if (!prefs.contains(file.name)) {
                    running()
                    val label = runCatching { store.describe(file).name }.getOrDefault(s(R.string.map_damaged))
                    prefs.edit().putString(file.name,label).apply()
                }
            }
        }) { files ->
            if (select) {
                val choices = listOf(BaseMap.Automatic,BaseMap.NaturalEarth) +
                    files.map { BaseMap.Package(it.nameWithoutExtension) }
                val labels = listOf(s(R.string.map_automatic),s(R.string.map_earth)) +
                    files.map { prefs.getString(it.name,"").orEmpty()+" · "+it.name.take(6) }
                val items = labels.mapIndexed { i,label -> if (store.selected == choices[i]) "✓ $label" else label }
                choose(s(R.string.map_base),items+s(R.string.map_add_offline)) { i ->
                    if (i == choices.size) show()
                    else { store.select(choices[i]); changed(null) }
                }
                return@task
            }
            choose(s(R.string.map_offline)+" · Natural Earth 5.1.2",
                listOf(s(R.string.map_import_map),s(R.string.map_pc_maps),
                    s(R.string.map_wifi)+" · "+(if (prefs.getBoolean("wifi",true)) "✓" else "−"),
                    s(R.string.map_regions)+" "+Boundaries.current(a).credit,s(R.string.map_osm)) +
                    files.map { prefs.getString(it.name,it.name.take(10)).orEmpty()+" · "+it.length()+" B" }) {
                when (it) {
                    0 -> pick(null)
                    1 -> catalog(null)
                    2 -> { prefs.edit().putBoolean("wifi",!prefs.getBoolean("wifi",true)).apply(); show() }
                    3 -> choose(s(R.string.map_regions),listOf(s(R.string.map_region_replace),s(R.string.map_region_remove))) { n ->
                        if (n==0) a.startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT)
                            .putExtra(Intent.EXTRA_LOCAL_ONLY,true).addCategory(Intent.CATEGORY_OPENABLE).setType("*/*"),8122)
                        else confirm(s(R.string.map_region_remove)) { regions(null) }
                    }
                    4 -> confirm(s(R.string.map_osm_source)) {
                        a.startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
                            .putExtra(Intent.EXTRA_LOCAL_ONLY,true).setType("*/*"),8123)
                    }
                    else -> manage(files[it-5])
                }
            }
        }
    }
    private fun buildLocal(uri: android.net.Uri) {
        task(initial=R.string.map_osm_read,block={
            require(uri.scheme == android.content.ContentResolver.SCHEME_CONTENT)
            requireNotNull(a.contentResolver.openInputStream(uri)).use { OsmExtract.prepare(it,::running) }
        }) { plan ->
            form(s(R.string.map_osm),listOf(s(R.string.map_osm_name) to "",s(R.string.map_osm_version) to "1")) { fields ->
                val (name,version) = fields
                require(OsmBuilder.valid(name,version))
                val count = plan.tiles.size
                confirm(a.getString(R.string.map_osm_confirm,name,version,count,plan.minZoom,plan.maxZoom,plan.spaceMiB)) {
                    task(block={ report ->
                        OsmBuilder.install(a.cacheDir,store,plan,name,version,::running,report)
                    },progress={ a.getString(R.string.map_osm_render,it,count) }) { region ->
                        store.select(BaseMap.Package(region.id))
                        changed(region)
                    }
                }
            }
        }
    }
    private fun pick(old: File?) {
        update=old
        a.startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT).addCategory(Intent.CATEGORY_OPENABLE)
            .putExtra(Intent.EXTRA_LOCAL_ONLY,true).setType("*/*"),8120)
    }
    private fun regions(uri: android.net.Uri?) {
        task(block={
            if (uri==null) Boundaries.replace(a,null)
            else requireNotNull(a.contentResolver.openInputStream(uri)).use { Boundaries.replace(a,it) }
            val places = Places(a,panel.mapStore,panel.mapSession)
            places.clearCache()
            Places.refresh(a)
        }) { changed(null); show() }
    }
    fun result(code: Int, result: Int, data: Intent?): Boolean {
        if (code !in 8120..8123) return false
        val uri = data?.data?.takeIf { result==Activity.RESULT_OK } ?: return true
        if (code==8123) { buildLocal(uri); return true }
        if (code==8122) { confirm(s(R.string.map_region_replace)) { regions(uri) }; return true }
        if (code==8120) confirm(s(R.string.map_import_confirm)) {
            task(block={ report ->
                a.contentResolver.openInputStream(uri)!!.use { store.install(it,null,false,update,::running,report) }
            }) { changed(null); show() }
        } else export?.let { r ->
            task(block={ a.contentResolver.openOutputStream(uri)!!.use { store.export(r,it) } }) { note(s(R.string.map_updated)) }
        }
        return true
    }
    private fun Region.summary() = "$name · v$version · $size B\nz$min–$max · ${bounds.south}, ${bounds.west} – ${bounds.north}, ${bounds.east}\n$credit"
    private fun delete(f: File) = confirm(s(R.string.map_delete)+" · "+s(R.string.map_offline)) {
        task(block={store.remove(f)}) { changed(null); show() }
    }
    private fun manage(f: File) {
        task(block={ runCatching { store.describe(f) }.getOrNull() }) { r ->
            if (r==null) { note(s(R.string.map_damaged)); delete(f); return@task }
            prefs.edit().putString(f.name,r.name).apply()
            choose(r.summary()+"\n"+DateFormat.getDateInstance().format(Date(r.installed))+" · "+s(R.string.map_private_storage),
                listOf(s(R.string.map_coverage),s(R.string.map_verify),s(R.string.map_update),s(R.string.map_export),s(R.string.map_delete))) {
                when(it) {
                    0 -> { store.select(BaseMap.Package(r.id)); changed(r) }
                    1 -> task(block={ store.verify(r,::running) }) { ok ->
                        note(if (ok) s(R.string.map_verified) else s(R.string.map_damaged))
                    }
                    2 -> pick(f)
                    3 -> confirm(s(R.string.map_rights)) {
                        export=r
                        a.startActivityForResult(Intent(Intent.ACTION_CREATE_DOCUMENT).setType("application/vnd.sqlite3")
                            .putExtra(Intent.EXTRA_LOCAL_ONLY,true).putExtra(Intent.EXTRA_TITLE,"region.mbtiles"),8121)
                    }
                    4 -> delete(f)
                }
            }
        }
    }
    private fun <T> paired(block: (PocketDriveApi)->T): T {
        val current = requireNotNull(panel.mapSession)
        if (prefs.getBoolean("wifi",true)) {
            val cm = a.getSystemService(android.net.ConnectivityManager::class.java)
            require(cm.getNetworkCapabilities(current.network ?: cm.activeNetwork)
                ?.hasTransport(android.net.NetworkCapabilities.TRANSPORT_WIFI)==true)
        }
        return current.open().use { transport=it; running(); block(it) }
    }
    private fun catalog(after: String?) {
        if (panel.mapSession==null) { note(s(R.string.map_pair)); return }
        task(block={
            paired { api ->
                val page = api.mapPackages(after)
                val array = page.getJSONArray("items")
                List(array.length()) { Region.remote(array.getJSONObject(it)) } to page.optString("next","").takeIf { it.length==64 }
            }
        }) { (items,next) ->
            if (items.isEmpty()) { note(s(R.string.map_pair)); return@task }
            choose(s(R.string.map_pc_maps),items.map { it.summary() }+listOfNotNull(next?.let { s(R.string.map_next) })) {
                if (it==items.size) catalog(next)
                else {
                    val r = items[it]
                    confirm(s(R.string.map_pc_maps)+"\n"+r.summary()) { download(r) }
                }
            }
        }
    }
    private fun download(r: Region) {
        task(r,{ report ->
            val partial = store.partial(r)
            val offset = partial.length().takeIf { it<r.size } ?: 0L
            paired { api ->
                api.mapContent(r.id,offset).use { response ->
                    val resume = response.code==206
                    if (resume) require(response.header("Content-Range")=="bytes $offset-${r.size-1}/${r.size}")
                    else require(response.code==200)
                    response.body!!.byteStream().use { store.install(it,r,resume,null,::running,report) }
                }
            }
        }) { prefs.edit().putString(r.id+".mbtiles",r.name).apply(); changed(null); show() }
    }
}
