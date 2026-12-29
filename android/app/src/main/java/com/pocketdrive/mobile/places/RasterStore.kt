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
                check: () -> Unit, progress: (Long) -> Unit) {
        root.mkdirs()
        val tmp = if (remote==null) File.createTempFile("local",".part",root) else partial(remote)
        try {
            val target = remote?.size ?: Region.MAX_SIZE
            var length = if (resume) tmp.length() else 0L
            if (remote!=null && root.usableSpace < target-length+16777216) throw LowStorage()
            FileOutputStream(tmp,resume).use { output ->
                val buffer = ByteArray(262144)
                while (true) {
                    check()
                    val n = input.read(buffer)
                    if (n<0) break
                    if (root.usableSpace < n+16777216) throw LowStorage()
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
        } finally { if (remote==null) tmp.delete() }
    }
    fun tiles(keys: List<AtlasView.Key>,signal: CancellationSignal): Pair<List<AtlasView.Tile>,String> {
        signal.throwIfCanceled()
        val sources = when (val mode = resolve()) {
            BaseMap.Automatic -> list()
            BaseMap.NaturalEarth -> return emptyList<AtlasView.Tile>() to ""
            is BaseMap.Package -> listOf(file(mode.id))
        }
        val credit = mutableListOf<String>()
        val found = mutableMapOf<AtlasView.Key,Bitmap>()
        for (f in sources) {
            if (found.size==keys.size) break
            signal.throwIfCanceled()
            try {
                open(f).use { db ->
                    val attribution = db.rawQuery("""SELECT value FROM metadata WHERE name='attribution'
                        AND length(CAST(value AS blob)) BETWEEN 1 AND 1024 LIMIT 1""",null,signal).use {
                        if (it.moveToFirst()) it.getString(0).trim() else ""
                    }
                    if (attribution.isEmpty()) return@use
                    val start = found.size
                    for (key in keys) {
                        signal.throwIfCanceled()
                        if (key in found) continue
                        val (z,x,y) = key
                        val col = Math.floorMod(x,1 shl z)
                        val k = "${f.name}/$z/$col/$y"
                        val bmp = cache.get(k) ?: db.rawQuery("""SELECT tile_data FROM tiles WHERE zoom_level=?
                            AND tile_column=? AND tile_row=? AND length(tile_data)<=1048576 LIMIT 1""",
                            arrayOf("$z","$col",Mercator.tms(z,y).toString()),signal).use {
                            if (it.moveToFirst()) decode(it.getBlob(0))?.also { b -> cache.put(k,b) } else null
                        }
                        if (bmp!=null) found[key]=bmp
                    }
                    if (found.size>start) credit.add(attribution)
                }
            } catch (_: android.database.SQLException) { /* Missing or corrupt packages fall back to overview. */ }
        }
        return found.map { AtlasView.Tile(it.key,it.value) } to credit.distinct().joinToString(" · ")
    }
    companion object { private val lock = Any() }
}
