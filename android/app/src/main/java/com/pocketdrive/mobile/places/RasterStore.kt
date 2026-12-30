package com.pocketdrive.mobile.places

import android.content.Context
import android.content.SharedPreferences
import android.database.sqlite.SQLiteDatabase
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.os.CancellationSignal
import android.util.LruCache
import com.pocketdrive.mobile.transport.hexDigest
import org.json.JSONObject
import java.io.*
import java.security.MessageDigest

internal data class Region(val id: String, val name: String, val version: String, val size: Long,
    val credit: String, val bounds: Bounds, val min: Int, val max: Int, val installed: Long = 0) {
    init {
        require(id.matches(Regex("[a-f0-9]{64}")) && size in 512..MAX_SIZE)
        require(name.isNotBlank() && credit.isNotBlank() && min in 0..22 && max in min..22)
        with(bounds) {
            Point(south,west); Point(north,east)
            require(west<east && south<north)
        }
    }
    companion object {
        const val MAX_SIZE = 32L * 1024 * 1024 * 1024
        fun remote(p: JSONObject): Region {
            val b = p.getJSONArray("bounds")
            return Region(p.getString("id"),p.getString("name"),p.getString("version"),p.getLong("size"),
                p.getString("attribution"),Bounds(b.getDouble(1),b.getDouble(0),b.getDouble(3),b.getDouble(2)),
                p.getInt("minZoom"),p.getInt("maxZoom"))
        }
    }
}

internal class LowStorage: IOException()

// Count immediately writable space. Do not ask Android to evict caches to make room for a map.
internal fun File.requireMapSpace(bytes: Long) {
    if (usableSpace < bytes) throw LowStorage()
}
internal class DuplicateMap: IOException()

/** Selection is independent of the viewport and all media layers. Package names are not unique. */
internal sealed class BaseMap(val key: String) {
    object Automatic : BaseMap("auto")
    object NaturalEarth : BaseMap("earth")
    data class Package(val id: String) : BaseMap(id) {
        init { require(id.matches(Regex("[a-f0-9]{64}"))) }
    }

    companion object {
        fun from(key: String?): BaseMap = when (key) {
            null, Automatic.key -> Automatic
            NaturalEarth.key -> NaturalEarth
            else -> runCatching { Package(key) }.getOrDefault(NaturalEarth)
        }
    }
}

internal class RasterStore(context: Context,
    private val preferences: SharedPreferences = context.getSharedPreferences("map_files", Context.MODE_PRIVATE)) {
    private val root = File(context.filesDir,"atlas")
    val selected: BaseMap get() = BaseMap.from(preferences.getString("baseMap",null))

    fun select(value: BaseMap) = synchronized(lock) {
        preferences.edit().putString("baseMap",value.key).apply()
    }

    // A missing explicit choice must never turn into a request for unrelated regions.
    // Recheck under the installation lock in case the selection changed during a map query.
    fun resolve(): BaseMap = synchronized(lock) {
        val mode = selected
        if (mode is BaseMap.Package && !file(mode.id).isFile) {
            select(BaseMap.NaturalEarth)
            BaseMap.NaturalEarth
        } else mode
    }
    private val cache = object: LruCache<String,Bitmap>(16*1024*1024) {
        override fun sizeOf(key: String,value: Bitmap) = value.allocationByteCount
    }
    private fun file(id: String, suffix: String = ".mbtiles"): File {
        require(id.matches(Regex("[a-f0-9]{64}")))
        return File(root,id+suffix)
    }
    fun partial(r: Region) = file(r.id,".part")
    fun export(r: Region, output: OutputStream) = file(r.id).inputStream().use { it.copyTo(output) }
    private fun open(f: File) = SQLiteDatabase.openDatabase(f.path,null,
        SQLiteDatabase.OPEN_READONLY or SQLiteDatabase.NO_LOCALIZED_COLLATORS,
        android.database.DatabaseErrorHandler { /* A damaged map must never delete the active package. */ })
    private fun inspect(f: File,id: String) = open(f).use { db ->
        fun scalar(sql: String) = db.rawQuery(sql,null).use { require(it.moveToFirst()); it.getString(0) }
        db.execSQL("PRAGMA trusted_schema=OFF")
        require(scalar("SELECT count(*) FROM sqlite_master WHERE type IN ('view','trigger') OR upper(sql) LIKE '%VIRTUAL TABLE%'")=="0")
        require(scalar("PRAGMA quick_check(1)")=="ok")
        require(scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('tiles','metadata')")=="2")
        require(scalar("SELECT count(*) FROM metadata").toInt()<=256)
        val meta = db.rawQuery("""SELECT name,value FROM metadata WHERE length(CAST(name AS blob))<=64
            AND length(CAST(value AS blob))<=1024""",null).rows { getString(0) to getString(1).trim() }.toMap()
        require(meta["format"] in setOf("png","jpg","jpeg") && (meta["scheme"] ?: "tms")=="tms")
        val b = meta.getValue("bounds").split(',').map(String::toDouble)
        require(b.size==4)
        require(scalar("""SELECT count(*) FROM tiles WHERE typeof(zoom_level)!='integer' OR
            typeof(tile_column)!='integer' OR typeof(tile_row)!='integer' OR zoom_level NOT BETWEEN 0 AND 22 OR
            tile_column NOT BETWEEN 0 AND (1<<zoom_level)-1 OR tile_row NOT BETWEEN 0 AND (1<<zoom_level)-1
            OR typeof(tile_data)!='blob' OR length(tile_data) NOT BETWEEN 24 AND 1048576""")=="0")
        val sample = db.rawQuery("SELECT tile_data FROM tiles LIMIT 1",null).use { require(it.moveToFirst()); it.getBlob(0) }
        require(decode(sample)!=null)
        Region(id,meta.getValue("name"),meta["version"] ?: "1",f.length(),meta.getValue("attribution"),
            Bounds(b[1],b[0],b[3],b[2]),scalar("SELECT min(zoom_level) FROM tiles").toInt(),
            scalar("SELECT max(zoom_level) FROM tiles").toInt(),f.lastModified())
    }
    private fun decode(bytes: ByteArray): Bitmap? {
        val opts = BitmapFactory.Options().apply { inJustDecodeBounds=true }
        BitmapFactory.decodeByteArray(bytes,0,bytes.size,opts)
        if (opts.outMimeType !in listOf("image/jpeg","image/png") || opts.outWidth!=opts.outHeight ||
            opts.outWidth !in listOf(256,512)) return null
        return BitmapFactory.decodeByteArray(bytes,0,bytes.size)
    }
    fun list() = root.listFiles().orEmpty().filter { it.extension=="mbtiles" }.sortedByDescending { it.lastModified() }
    fun describe(file: File) = inspect(file,file.nameWithoutExtension)
    fun remove(f: File) = synchronized(lock) {
        require(f.parentFile==root)
        check(f.delete())
        if (selected.key == f.nameWithoutExtension) select(BaseMap.NaturalEarth)
        preferences.edit().remove(f.name).apply()
        cache.evictAll()
    }
    private fun hash(f: File, check: () -> Unit): String {
        val digest = MessageDigest.getInstance("SHA-256")
        f.inputStream().use { input ->
            val bytes = ByteArray(262144)
            while (true) {
                check()
                val n = input.read(bytes)
                if (n<0) break
                digest.update(bytes,0,n)
            }
        }
        return digest.digest().hexDigest()
    }
    fun verify(r: Region, check: () -> Unit) = hash(file(r.id),check)==r.id
    fun install(input: InputStream, remote: Region?, resume: Boolean, old: File?,
                check: () -> Unit, progress: (Long) -> Unit): Region {
        root.mkdirs()
        val tmp = if (remote==null) File.createTempFile("local",".part",root) else partial(remote)
        try {
            val target = remote?.size ?: Region.MAX_SIZE
            var length = if (resume) tmp.length() else 0L
            if (remote!=null) root.requireMapSpace(target-length+16777216)
            FileOutputStream(tmp,resume).use { output ->
                val buffer = ByteArray(262144)
                while (true) {
                    check()
                    val n = input.read(buffer)
                    if (n<0) break
                    root.requireMapSpace(n+16777216L)
                    length += n
                    require(length<=target)
                    output.write(buffer,0,n)
                    progress(length)
                }
                output.fd.sync()
            }
            if (remote!=null && length!=target) throw EOFException()
            val id = hash(tmp,check)
            if (remote!=null && remote.id!=id) { tmp.delete(); throw IOException() }
            val region = inspect(tmp,id)
            check()
            synchronized(lock) {
                if (file(id).exists() && old!=file(id)) { tmp.delete(); throw DuplicateMap() }
                check(tmp.renameTo(file(id)))
                if (old!=null && old!=file(id) && old.exists() && !old.delete()) {
                    file(id).delete()
                    throw IOException()
                }
                if (old!=null && old!=file(id)) {
                    if (selected.key==old.nameWithoutExtension) select(BaseMap.Package(id))
                    preferences.edit().remove(old.name).apply()
                }
                preferences.edit().putString(file(id).name,region.name).apply()
                cache.evictAll()
            }
            return region
        } finally { if (remote==null) tmp.delete() }
    }
    private class Reader(val db: SQLiteDatabase, val credit: String, bounds: List<Double>) {
        private val west = Mercator.x(bounds[0])
        private val south = Mercator.y(bounds[1])
        private val east = Mercator.x(bounds[2])
        private val north = Mercator.y(bounds[3])

        fun covers(key: AtlasView.Key): Boolean {
            val n = 1 shl key.z
            val x = Math.floorMod(key.x,n)
            // A shared edge is not coverage. Allow for projection roundoff at z22.
            val epsilon = 1e-7
            return x + 1 > west * n + epsilon && x < east * n - epsilon &&
                key.y + 1 > north * n + epsilon && key.y < south * n - epsilon
        }
    }

    private fun reader(source: File, signal: CancellationSignal): Reader? {
        val db = open(source)
        try {
            db.execSQL("PRAGMA trusted_schema=OFF")
            val meta = db.rawQuery("""SELECT name,value FROM metadata WHERE name IN ('attribution','bounds')
                AND length(CAST(value AS blob)) BETWEEN 1 AND 1024 LIMIT 256""",null,signal)
                .rows { getString(0) to getString(1).trim() }.toMap()
            val credit = meta["attribution"].orEmpty()
            val bounds = meta["bounds"]?.split(',')?.mapNotNull { it.toDoubleOrNull() }
            if (credit.isNotEmpty() && bounds?.size == 4) return Reader(db,credit,bounds)
            db.close()
            return null
        } catch (e: Exception) {
            db.close()
            throw e
        }
    }

    private fun readTile(source: File, db: SQLiteDatabase, key: AtlasView.Key, signal: CancellationSignal): Bitmap? {
        val (z, x, y) = key
        val cacheKey = "${source.name}/$z/$x/$y"
        cache.get(cacheKey)?.let { return it }
        return db.rawQuery("""SELECT tile_data FROM tiles WHERE zoom_level=?
            AND tile_column=? AND tile_row=? AND length(tile_data)<=1048576 LIMIT 1""",
            arrayOf("$z","$x",Mercator.tms(z,y).toString()),signal).use {
            if (it.moveToFirst()) decode(it.getBlob(0))?.also { b -> cache.put(cacheKey,b) } else null
        }
    }

    fun tiles(keys: List<AtlasView.Key>,signal: CancellationSignal): Pair<List<AtlasView.Tile>,String> {
        signal.throwIfCanceled()
        val sources = when (val mode = resolve()) {
            BaseMap.Automatic -> list()
            BaseMap.NaturalEarth -> return emptyList<AtlasView.Tile>() to ""
            is BaseMap.Package -> listOf(file(mode.id))
        }
        val pending = keys.take(64).filter { it.z in 0..22 && it.y in 0 until (1 shl it.z) }.toMutableSet()
        val credits = linkedSetOf<String>()
        val found = mutableMapOf<AtlasView.Key,AtlasView.Tile>()
        val readers = LinkedHashMap<File,Reader>(8, .75f, true)
        val unavailable = mutableSetOf<File>()
        try {
            // Finish exact matches across all selected packages before trying
            // coarser parents. Group siblings and wrapped copies before reading.
            for (levels in 0..5) {
                signal.throwIfCanceled()
                if (pending.none { it.z >= levels }) break
                val groups = pending.filter { it.z >= levels }.groupBy {
                    val z = it.z - levels
                    AtlasView.Key(z, Math.floorMod(it.x shr levels, 1 shl z), it.y shr levels)
                }
                for (source in sources) {
                    if (pending.isEmpty()) break
                    signal.throwIfCanceled()
                    if (source in unavailable) continue
                    try {
                        // Share each connection across levels while bounding the
                        // number of open files for very large map collections.
                        val opened = readers[source] ?: run {
                            if (readers.size >= 8) readers.remove(readers.keys.first())?.db?.close()
                            reader(source, signal)?.also { readers[source] = it }
                        }
                        if (opened == null) { unavailable.add(source); continue }
                        for ((parent, children) in groups) {
                            // A parent can span a much larger area than the street extract.
                            // Leave uncovered siblings available for the next package or the atlas.
                            val targets = children.filter { it in pending && (levels == 0 || opened.covers(it)) }
                            if (targets.isEmpty()) continue
                            signal.throwIfCanceled()
                            val image = readTile(source, opened.db, parent, signal) ?: continue
                            for (child in targets) {
                                pending.remove(child)
                                found[child] = AtlasView.Tile(child, image, levels)
                            }
                            credits.add(opened.credit)
                        }
                    } catch (_: android.database.SQLException) {
                        readers.remove(source)?.db?.close()
                        unavailable.add(source)
                    }
                }
            }
            signal.throwIfCanceled()
            return found.values.toList() to credits.joinToString(" · ")
        } finally {
            readers.values.forEach { it.db.close() }
        }
    }
    companion object { private val lock = Any() }
}
