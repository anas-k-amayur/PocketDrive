package com.pocketdrive.mobile.places

import android.database.Cursor
import com.pocketdrive.mobile.backup.RemoteMedia
import kotlin.math.*

/** The same projection is used for markers, summary, review grids, bulk actions and trips. */
internal class PhotoQuery(
    filter: PlaceFilter, server: String, connected: Boolean, localMask: Int, seen: Long,
    identify: Boolean, allowRetainedGps: Boolean, deviceName: String, permitted: Boolean = true,
) {
    private val args = mutableListOf<String>()
    val bindings: Array<String> get() = args.toTypedArray()
    val sql: String

    init {
        val f = filter
        val where = mutableListOf<String>()
        fun add(test: String, vararg values: Any) {
            where += test
            args += values.map(Any::toString)
        }
        args += server
        args += deviceName
        val online = if (connected) "s.last_available=1" else "0"
        val city = if (identify) "p.city" else "NULL"
        val country = if (identify) "p.country" else "NULL"
        fun region(field: String) = if (identify) field else "NULL"
        val local = """p.seen >= $seen AND p.local_key IS NOT NULL AND (
            ($localMask & CASE WHEN p.mime LIKE 'video/%' THEN 2 ELSE 1 END) <> 0)"""
        val exposeGps = when {
            allowRetainedGps -> "1"
            permitted -> "($local OR p.effective_source IN ('manual','sync'))"
            else -> "p.effective_source IN ('manual','sync')"
        }
        val showRemote = """(p.asset IS NULL OR (p.server=(SELECT selected FROM scope)
            AND EXISTS(SELECT 1 FROM authorized_folders a WHERE a.server_id=p.server AND a.folder_id=p.folder)))"""
        // A paired PC can supply a point independently of a revoked local grant.
        // Never reuse the private point's place label, radius vector or projected Y
        // when displaying a different synchronized point.
        val useRemote = """m.id IS NOT NULL AND p.remote_action IN ('original','clear','sync')
            AND p.remote_lat IS NOT NULL AND p.effective_lat IS NOT NULL"""
        fun allowed(value: String, fallback: String = "NULL") =
            if (allowRetainedGps) value else "CASE WHEN $exposeGps THEN $value ELSE $fallback END"
        val projection = """WITH scope AS (SELECT ? selected, ? device), base AS (
            SELECT p.id,p.local_key,($local) AS present,p.file_name,p.album,p.mime,p.captured,p.utc_offset,
            CASE WHEN p.effective_lat IS NOT NULL THEN 'indexed' WHEN $local THEN p.status
                 ELSE coalesce(p.remote_status,p.status) END status,
            ${allowed("p.effective_lat","CASE WHEN $useRemote THEN p.remote_lat END")} lat,
            ${allowed("p.effective_lon","CASE WHEN $useRemote THEN p.remote_lon END")} lon,
            ${allowed("p.world_y","(90-p.remote_lat)/180.0")} world_y,
            ${allowed("p.unit_x")} unit_x,${allowed("p.unit_y")} unit_y,${allowed("p.unit_z")} unit_z,
            ${allowed("p.effective_source","'sync'")} gps,coalesce(${allowed(country)},'') country,
            ${allowed(region("p.region_state"))} region_state,${allowed(region("p.district"))} district,
            ${allowed(region("p.region_city"))} region_city,
            CASE WHEN p.effective_lat IS NULL OR NOT ($exposeGps) THEN '' ELSE coalesce(nullif(o.name,''),
                CASE WHEN o.id IS NULL THEN nullif(p.remote_name,'') END,$city,'') END label,
            CASE WHEN p.conflict=1 AND p.remote_action IN ('removed','hidden','deleted') THEN p.remote_action
                ELSE coalesce(o.action,p.remote_action,'original') END action,p.conflict,
            coalesce((SELECT display_name FROM authorized_folders a WHERE a.server_id=p.server AND a.folder_id=p.folder),
                (SELECT device FROM scope)) device,
            m.id replica,m.media_key,m.file_name remote_file,m.relative_path,m.album remote_album,m.mime remote_mime,
            m.captured remote_capture,m.modified,m.size,m.sha256,m.backed_up,m.verified,m.state,m.destination,
            m.asset_id,m.folder_id,m.location_name,
            CASE WHEN m.state='verified' AND $online THEN CASE WHEN $local THEN 'BOTH' ELSE 'REMOTE' END
                 WHEN m.state='verified' THEN 'OFFLINE' WHEN m.state='missing' THEN 'MISSING' ELSE 'LOCAL' END badge,
            strftime('%Y-%m-%d',nullif(p.captured,0)/1000,'unixepoch',coalesce(p.utc_offset,'localtime')) day
            FROM place_media p LEFT JOIN place_manual o ON p.id=o.id
            LEFT JOIN manifest m ON m.rowid=(
                SELECT r.rowid FROM manifest r
                LEFT JOIN storage_locations rs ON rs.server_id=r.server AND rs.location_id=r.destination
                WHERE r.server=p.server AND r.folder_id=p.folder AND r.asset_id=p.asset
                AND (r.state='missing' OR (r.state='verified' AND r.verified>0))
                ORDER BY r.state='verified' DESC,rs.last_available DESC,r.verified DESC,r.id LIMIT 1)
            LEFT JOIN storage_locations s ON m.server=s.server_id AND m.destination=s.location_id
            WHERE $showRemote AND (($local) OR m.id IS NOT NULL)
            AND ($exposeGps OR p.effective_lat IS NULL OR ($useRemote))
            AND NOT EXISTS (SELECT 1 FROM place_excluded e WHERE e.album=p.album)
        )"""
        when (f.section) {
            Section.MAP -> add("lat IS NOT NULL")
            Section.WITHOUT_LOCATION -> add("status IN ('none','no_gps') AND lat IS NULL AND action NOT IN ('hidden','removed','deleted')")
            Section.PENDING -> add("status='pending'")
            Section.DENIED -> add("status='denied'")
            Section.FAILED -> add("status IN ('failed','unsupported','corrupt','unavailable')")
            Section.HIDDEN -> add("action IN ('hidden','removed')")
            Section.CONFLICTS -> add("conflict=1")
            Section.ALL -> Unit
        }
        when (f.source) {
            MediaSource.DEVICE -> add("present=1")
            MediaSource.BACKED_UP -> add("state='verified'")
            MediaSource.BACKUP_ONLY -> add("present=0 AND state='verified'")
            MediaSource.LOCAL_ONLY -> add("present=1 AND coalesce(state,'')<>'verified'")
            MediaSource.UNAVAILABLE -> add("badge IN ('OFFLINE','MISSING')")
            MediaSource.ALL -> Unit
        }
        if (f.text.isNotBlank()) {
            val pattern = "%" + f.text.trim().replace("!", "!!").replace("%","!%").replace("_","!_") + "%"
            add("(file_name LIKE ? ESCAPE '!' OR album LIKE ? ESCAPE '!' OR label LIKE ? ESCAPE '!' OR country LIKE ? ESCAPE '!')",
                pattern,pattern,pattern,pattern)
        }
        if (f.ids.isNotEmpty()) add("id IN (" + f.ids.joinToString(",") + ")")
        if (f.album.isNotEmpty()) add("album=?", f.album)
        if (f.device.isNotEmpty()) add("device=?", f.device)
        if (f.name.isNotEmpty()) add("label=?", f.name)
        if (f.country.isNotEmpty()) add("country=?", f.country)
        if (f.state.isNotEmpty()) add("region_state=?", f.state)
        if (f.district.isNotEmpty()) add("district=?", f.district)
        if (f.city.isNotEmpty()) add("region_city=?", f.city)
        if (f.gps.isNotEmpty()) add("gps=?", f.gps)
        if (f.day.isNotEmpty()) add("day LIKE ?", f.day + "%")
        if (f.start != null) add("captured>=?", f.start)
        if (f.endExclusive != null) add("captured<?", f.endExclusive)
        if (f.video != null) add(if (f.video) "mime LIKE 'video/%'" else "mime LIKE 'image/%'")
        if (f.trip != null) add("id IN (SELECT id FROM place_member WHERE trip=?)", f.trip)
        if (f.bounds != Bounds()) with(f.bounds) {
            // rawQuery binds strings. The permission-sensitive CASE projection
            // loses SQLite column affinity, so coerce the parameters to numbers.
            add("lat BETWEEN CAST(? AS REAL) AND CAST(? AS REAL)",
                if (south <= -85.0511) -90.0 else south, if (north >= 85.0511) 90.0 else north)
            if (west <= east) add("lon BETWEEN CAST(? AS REAL) AND CAST(? AS REAL)", west,east)
            else add("(lon>=CAST(? AS REAL) OR lon<=CAST(? AS REAL))", west,east)
        }
        f.near?.let {
            require(it.radius.isFinite() && it.radius > 0)
            val (x,y,z) = unitVector(it.point)
            val cutoff = cos(min(PI,it.radius / EARTH_RADIUS))
            add("(unit_x*? + unit_y*? + unit_z*?) >= CAST(? AS REAL)",x,y,z,cutoff)
        }
        sql = projection + ", hits AS (SELECT * FROM base WHERE " + where.joinToString(" AND ").ifEmpty { "1" } + ") "
    }

    companion object {
        const val EARTH_RADIUS = 6_371_008.8
        fun unitVector(point: Point): Triple<Double,Double,Double> {
            val phi = Math.toRadians(point.lat)
            val lambda = Math.toRadians(point.lon)
            return Triple(cos(phi)*cos(lambda), cos(phi)*sin(lambda), sin(phi))
        }

        fun read(c: Cursor): PlacePhoto = with(c) {
            fun s(name: String) = getString(getColumnIndexOrThrow(name)).orEmpty()
            fun n(name: String) = getLong(getColumnIndexOrThrow(name))
            val remote = if (s("replica").isEmpty()) null else RemoteMedia(
                s("replica"), s("media_key"), s("remote_file"), s("relative_path"), s("remote_album"),
                s("remote_mime"), n("remote_capture"), n("modified"), n("size"), s("sha256"),
                n("backed_up"), n("verified"), s("state"), s("destination"), s("asset_id"),
                s("folder_id"), s("location_name"))
            val point = if (isNull(getColumnIndexOrThrow("lat"))) null else
                Point(getDouble(getColumnIndexOrThrow("lat")),getDouble(getColumnIndexOrThrow("lon")))
            PlacePhoto(n("id"), s("file_name"), s("local_key").takeIf { n("present")==1L },
                remote, point, s("label"), s("country"), n("captured"), s("album"), s("device"),
                s("gps"), s("status"), Badge.valueOf(s("badge")))
        }
    }
}

