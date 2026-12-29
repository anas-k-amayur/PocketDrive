package com.pocketdrive.mobile.places

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.database.Cursor
import android.database.sqlite.SQLiteDatabase
import android.os.Build
import android.os.CancellationSignal
import com.pocketdrive.mobile.backup.BackupStore
import com.pocketdrive.mobile.connection.ConnectedServer
import com.pocketdrive.mobile.security.TrustedServers
import kotlin.math.*

internal inline fun <T> SQLiteDatabase.write(block: () -> T): T {
    beginTransactionNonExclusive()
    return try { block().also { setTransactionSuccessful() } } finally { endTransaction() }
}

internal inline fun <T> Cursor.rows(transform: Cursor.() -> T): List<T> = use {
    buildList { while (moveToNext()) add(transform()) }
}

class Places(context: Context, internal val store: BackupStore, internal val session: ConnectedServer?,
             internal val signal: CancellationSignal? = null) {
    internal val app = context.applicationContext
    private val region by lazy { Boundaries.current(app) }
    private val DATASET get() = region.version
    internal val settings = prefs(app)
    internal val db get() = store.writableDatabase
    private val trusted by lazy { runCatching { TrustedServers(app).last() }.getOrNull() }
    internal val server get() = trusted?.id.orEmpty()
    internal val connected get() = server.isNotBlank() && session?.trusted?.id == server &&
        session.trusted.deviceId == trusted?.deviceId

    internal fun query(filter: PlaceFilter): PhotoQuery {
        val allowed = permitted(app)
        return PhotoQuery(filter, server, connected, mediaAccess(app), settings.getLong("seen", Long.MAX_VALUE),
            settings.getBoolean("identify", true), allowed && fullAccess(app), Build.MODEL, allowed)
    }

    internal fun select(filter: PlaceFilter, sql: String): Cursor {
        signal?.throwIfCanceled()
        val q = query(filter)
        return db.rawQuery(q.sql + sql, q.bindings, signal)
    }

    fun photos(filter: PlaceFilter, offset: Int = 0, limit: Int = 60): List<PlacePhoto> {
        val order = if (filter.oldestFirst) "ASC" else "DESC"
        val page = limit.coerceIn(1,500)
        return select(filter,"SELECT * FROM hits ORDER BY captured $order,id $order LIMIT $page OFFSET " +
            offset.coerceAtLeast(0)).rows { PhotoQuery.read(this) }
    }

    fun count(filter: PlaceFilter): Int = select(filter,"SELECT count(*) FROM hits")
        .use { it.moveToFirst(); it.getInt(0) }

    fun stats(): IndexStats = select(PlaceFilter(section=Section.ALL),"""SELECT count(*),
        sum(lat IS NOT NULL),sum(status IN ('none','no_gps') AND lat IS NULL AND action NOT IN ('hidden','removed')),
        sum(status='pending'),sum(status='denied'),sum(status IN ('failed','unsupported','corrupt','unavailable'))
        FROM hits""").use { c ->
            c.moveToFirst()
            IndexStats(c.getInt(0),c.getInt(1),c.getInt(2),c.getInt(3),c.getInt(4),c.getInt(5))
        }

    private fun Cursor.bounds(): Bounds {
        fun v(name: String) = getDouble(getColumnIndexOrThrow(name))
        val wrapped = v("shift_max") - v("shift_min") < v("east") - v("west")
        fun wrap(lon: Double) = if (lon > 180) lon - 360 else lon
        return Bounds(v("south"),if (wrapped) wrap(v("shift_min")) else v("west"),
            v("north"),if (wrapped) wrap(v("shift_max")) else v("east"))
    }

    fun extent(filter: PlaceFilter): Bounds? =
        select(filter,"SELECT $EXTENT FROM hits").use { if (it.moveToFirst() && !it.isNull(0)) it.bounds() else null }

    fun markers(filter: PlaceFilter, zoom: Double, cellPixels: Int = 80): List<Marker> {
        var cells = 256.0 * 2.0.pow(zoom.coerceIn(0.0,24.0)) / cellPixels.coerceAtLeast(1)
        require(cells.isFinite())
        // Never silently truncate dense regions. Retry with a coarser grid if a tablet or a
        // very small requested cell size would exceed the bounded thumbnail/render budget.
        while (true) {
            val result = select(filter,markerQuery(cells)).rows {
                val b = bounds()
                val photo = PhotoQuery.read(this)
                val count = getInt(getColumnIndexOrThrow("amount"))
                val badge = if (getString(getColumnIndexOrThrow("low"))==getString(getColumnIndexOrThrow("high")))
                    photo.badge else Badge.MIXED
                val mid = (b.west+b.east)/2 + if (b.west>b.east) 180 else 0
                Marker(Point((b.south+b.north)/2, if (mid>180) mid-360 else mid),b,count,badge,photo)
            }
            if (result.size <= 400) return result
            cells /= 2
        }
    }

    fun groups(filter: PlaceFilter, by: GroupBy, offset: Int = 0): List<PlaceGroup> {
        if (by in listOf(GroupBy.YEAR,GroupBy.MONTH,GroupBy.DAY,GroupBy.TRIP) &&
            !settings.getBoolean("timeline",true)) return emptyList()
        val trip = by==GroupBy.TRIP
        val key = when (by) {
            GroupBy.COUNTRY -> "country"
            GroupBy.MANUAL -> "CASE WHEN gps='manual' THEN label END"
            GroupBy.RECENT,GroupBy.FREQUENT -> "coalesce(nullif(label,''),country)"
            GroupBy.YEAR -> "substr(day,1,4)"
            GroupBy.MONTH -> "substr(day,1,7)"
            GroupBy.DAY -> "day"
            GroupBy.TRIP -> "t.name"
            GroupBy.ALBUM -> "album"
            GroupBy.DEVICE -> "device"
            GroupBy.CITY -> "label"
            GroupBy.STATE -> "region_state"
            GroupBy.DISTRICT -> "district"
            GroupBy.CITY_BOUNDARY -> "region_city"
        }
        val join = if (trip) "JOIN place_member pm ON pm.id=h.id JOIN place_trip t ON t.id=pm.trip" else ""
        val tripKey = if (trip) "t.id" else "NULL"
        val order = if (by in listOf(GroupBy.RECENT,GroupBy.YEAR,GroupBy.MONTH,GroupBy.DAY,GroupBy.TRIP))
            "last_date DESC" else "amount DESC"
        val page = offset.coerceAtLeast(0)
        return select(filter,""", grouped AS (
            SELECT $EXTENT,$key group_label,$tripKey trip_id,count(*) amount,
            min(h.id) representative,min(nullif(captured,0)) first_date,max(captured) last_date
            FROM hits h $join WHERE ($key)<>'' GROUP BY group_label,trip_id
            ORDER BY $order, group_label LIMIT 100 OFFSET $page)
            SELECT h.*,g.* FROM grouped g JOIN hits h ON h.id=g.representative ORDER BY $order,group_label""").rows {
            fun n(name: String) = getLong(getColumnIndexOrThrow(name))
            PlaceGroup(getString(getColumnIndexOrThrow("group_label")),n("amount").toInt(),bounds(),
                n("first_date"),n("last_date"),PhotoQuery.read(this),n("trip_id").takeIf { trip })
        }
    }

    internal fun identify(id: Long, point: Point) {
        val enabled = settings.getBoolean("identify",true)
        val (x,y,z) = PhotoQuery.unitVector(point)
        val country = if (enabled) World.countryAt(app,point.lat,point.lon) else null
        val match = if (enabled) region.lookup(point.lat,point.lon) else null
        val city = if (enabled) match?.label ?: World.cityAt(app,point.lat,point.lon) else null
        db.execSQL("""UPDATE place_media SET world_y=?,unit_x=?,unit_y=?,unit_z=?,country=?,city=?,
            region_state=?,district=?,region_city=?,dataset=? WHERE id=? AND effective_lat=? AND effective_lon=?""",
            arrayOf<Any?>(Mercator.y(point.lat),x,y,z,country,city,match?.state,match?.district,match?.city,if (enabled) DATASET else 0,id,point.lat,point.lon))
    }

    internal fun project(id: Long) {
        db.execSQL(PlaceSchema.project+" WHERE id=?",arrayOf(id))
        db.rawQuery("SELECT effective_lat,effective_lon FROM place_media WHERE id=? AND effective_lat IS NOT NULL",
            arrayOf(id.toString())).use { c -> if (c.moveToFirst()) identify(id,Point(c.getDouble(0),c.getDouble(1))) }
    }

    internal fun affected(filter: PlaceFilter, action: (String) -> Unit) {
        val q = query(filter)
        db.execSQL("CREATE TEMP TABLE IF NOT EXISTS place_selection(id INTEGER PRIMARY KEY)")
        db.execSQL("DELETE FROM place_selection")
        db.execSQL(q.sql+" INSERT INTO place_selection SELECT id FROM hits", q.bindings)
        action("SELECT id FROM place_selection")
        db.execSQL("DELETE FROM place_selection")
    }

    fun edit(filter: PlaceFilter, action: Edit, point: Point? = null, name: String = ""): Int {
        val manual = action==Edit.MANUAL
        require(!manual || point!=null)
        require(name.length<=120 && name.none(Char::isISOControl))
        val size = db.write {
            var count = 0
            affected(filter) { ids ->
                db.execSQL("""INSERT OR REPLACE INTO place_manual(id,action,lat,lon,name,dirty,base,version)
                    SELECT id,?,?,?,?,1,revision,coalesce((SELECT version FROM place_manual m WHERE m.id=p.id),0)+1
                    FROM place_media p WHERE id IN ($ids)""",arrayOf<Any?>(action.name.lowercase(),
                    point?.lat.takeIf { manual },point?.lon.takeIf { manual },name.takeIf { manual }))
                count = db.rawQuery("SELECT changes()",null).use { it.moveToFirst();it.getInt(0) }
                db.execSQL("UPDATE place_media SET conflict=0 WHERE id IN ($ids)")
                db.execSQL(PlaceSchema.project+" WHERE id IN ($ids)")
                if (manual) {
                    val p = requireNotNull(point)
                    val (x,y,z) = PhotoQuery.unitVector(p)
                    val enabled = settings.getBoolean("identify",true)
                    val match = if (enabled) region.lookup(p.lat,p.lon) else null
                    db.execSQL("""UPDATE place_media SET world_y=?,unit_x=?,unit_y=?,unit_z=?,country=?,city=?,
                        region_state=?,district=?,region_city=?,dataset=?
                        WHERE id IN ($ids)""",arrayOf<Any?>(Mercator.y(p.lat),x,y,z,
                        if (enabled) World.countryAt(app,p.lat,p.lon) else null,
                        if (enabled) match?.label ?: World.cityAt(app,p.lat,p.lon) else null,
                        match?.state,match?.district,match?.city,if (enabled) DATASET else 0))
                } else if (action == Edit.CLEAR) fillCache()
            }
            count
        }
        if (settings.getBoolean("sync",false)) PlaceWorker.syncSoon(app)
        return size
    }

    fun resolve(filter: PlaceFilter, keepPhone: Boolean) {
        db.write {
            affected(filter.copy(section=Section.CONFLICTS)) { ids ->
                if (keepPhone) db.execSQL("""UPDATE place_manual SET dirty=1,
                    base=(SELECT revision FROM place_media p WHERE p.id=place_manual.id) WHERE id IN ($ids)""")
                else db.execSQL("DELETE FROM place_manual WHERE id IN ($ids)")
                db.execSQL("UPDATE place_media SET conflict=0 WHERE id IN ($ids)")
                db.execSQL(PlaceSchema.project+" WHERE id IN ($ids)")
                fillCache()
            }
        }
        if (keepPhone) PlaceWorker.syncSoon(app)
    }

    internal fun fillCache() {
        val version = if (settings.getBoolean("identify",true)) DATASET else 0
        while (true) {
            signal?.throwIfCanceled()
            val batch = db.rawQuery("""SELECT id,effective_lat,effective_lon FROM place_media
                WHERE effective_lat IS NOT NULL AND (world_y IS NULL OR dataset<>$version) LIMIT 128""",null)
                .rows { getLong(0) to Point(getDouble(1),getDouble(2)) }
            if (batch.isEmpty()) return
            db.write { for ((id,p) in batch) identify(id,p) }
            if (version != (if (settings.getBoolean("identify",true)) DATASET else 0)) return
        }
    }

    fun clearCache() = db.execSQL("UPDATE place_media SET country=NULL,city=NULL,region_state=NULL,district=NULL,region_city=NULL,dataset=0")

    fun clear(keepManual: Boolean) {
        setIndexing(app,false)
        settings.edit().putBoolean("sync",false).apply()
        db.write {
            clearTimeline()
            db.execSQL("DELETE FROM place_cursor")
            if (!keepManual) db.execSQL("DELETE FROM place_manual")
            db.execSQL("""UPDATE place_media SET lat=NULL,lon=NULL,altitude=NULL,accuracy=NULL,gps_time=NULL,
                source=NULL,utc_offset=NULL,status='pending',indexed_at=NULL,attempts=0,retry_at=0,
                remote_action=NULL,remote_lat=NULL,remote_lon=NULL,remote_name=NULL,remote_status=NULL,
                revision=0,conflict=0""")
            db.execSQL(PlaceSchema.project)
            if (keepManual) fillCache()
        }
    }

    fun exclude(album: String, excluded: Boolean) {
        db.execSQL(if (excluded) "INSERT OR IGNORE INTO place_excluded VALUES(?)"
            else "DELETE FROM place_excluded WHERE album=?",arrayOf(album))
        if (!excluded) refresh(app)
    }
    fun excluded() = db.rawQuery("SELECT album FROM place_excluded ORDER BY album",null).rows { getString(0) }
    fun sync() = PlaceSync(this).run()

    fun saved() = db.rawQuery("SELECT id,name,lat,lon,radius,icon FROM place_saved ORDER BY name",null)
        .rows { SavedPlace(getLong(0),getString(1),Point(getDouble(2),getDouble(3)),getDouble(4),getString(5)) }
    fun save(place: SavedPlace) {
        require(place.name.isNotBlank() && place.name.length<=160 && place.radius.isFinite() && place.radius>0)
        db.execSQL("INSERT OR REPLACE INTO place_saved VALUES(?,?,?,?,?,?)",arrayOf<Any?>(
            place.id.takeIf { it>0 },place.name,place.point.lat,place.point.lon,place.radius,place.icon.take(24)))
    }
    fun deleteSaved(id: Long) = db.execSQL("DELETE FROM place_saved WHERE id=?",arrayOf(id))

    private val trips get() = Trips(this)
    fun createTrip(name: String, filter: PlaceFilter): Long = trips.create(name,filter)
    fun renameTrip(id: Long, name: String) = trips.rename(id,name)
    fun deleteTrip(id: Long) = trips.delete(id)
    fun addToTrip(id: Long, filter: PlaceFilter) = trips.modify(id,filter,true)
    fun removeFromTrip(id: Long, filter: PlaceFilter) = trips.modify(id,filter,false)
    fun regenerate(rules: TripRules = TripRules()) = trips.generate(rules)
    fun clearTimeline() = trips.clear()

    companion object {
        private const val EXTENT = """min(lat) south,min(lon) west,max(lat) north,max(lon) east,
            min(CASE WHEN lon<0 THEN lon+360 ELSE lon END) shift_min,
            max(CASE WHEN lon<0 THEN lon+360 ELSE lon END) shift_max"""
        internal fun markerQuery(cells: Double) = """, buckets AS (
            SELECT $EXTENT,count(*) amount,min(id) representative,min(badge) low,max(badge) high
            FROM hits WHERE lat IS NOT NULL
            GROUP BY CAST((lon+180.0)/360.0*$cells AS INTEGER),CAST(world_y*$cells AS INTEGER)
            LIMIT 401)
            SELECT h.*,b.* FROM buckets b JOIN hits h ON h.id=b.representative"""
        fun prefs(context: Context) = context.getSharedPreferences("places",Context.MODE_PRIVATE)
        private fun granted(c: Context, permission: String) =
            c.checkSelfPermission(permission)==PackageManager.PERMISSION_GRANTED
        fun permitted(context: Context) = granted(context,Manifest.permission.ACCESS_MEDIA_LOCATION)
        internal fun fullAccess(c: Context) = if (Build.VERSION.SDK_INT<33) granted(c,Manifest.permission.READ_EXTERNAL_STORAGE)
            else granted(c,Manifest.permission.READ_MEDIA_IMAGES) && granted(c,Manifest.permission.READ_MEDIA_VIDEO)
        internal fun mediaAccess(c: Context): Int {
            if (fullAccess(c) || (Build.VERSION.SDK_INT>=34 && granted(c,Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED))) return 3
            if (Build.VERSION.SDK_INT<33) return 0
            return (if (granted(c,Manifest.permission.READ_MEDIA_IMAGES)) 1 else 0) +
                (if (granted(c,Manifest.permission.READ_MEDIA_VIDEO)) 2 else 0)
        }
        fun refresh(context: Context) = PlaceWorker.refresh(context)
        fun setIndexing(context: Context, enabled: Boolean, rebuild: Boolean = false) =
            PlaceWorker.enable(context,enabled,rebuild)
    }
}
