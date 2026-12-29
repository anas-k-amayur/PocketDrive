package com.pocketdrive.mobile.places

import com.pocketdrive.mobile.transport.ApiFailure
import com.pocketdrive.mobile.transport.PocketDriveApi
import org.json.JSONObject
import java.io.IOException

/** Optimistic concurrency with per-folder durable high-water marks. Incoming revisions never
 * replace an unacknowledged edit. A retry can recognize an identical already-committed write. */
internal class PlaceSync(private val repo: Places) {
    private val db get() = repo.db
    private val server get() = repo.server
    private lateinit var folder: String
    private lateinit var profile: String

    private fun enabled(): Boolean {
        repo.signal?.throwIfCanceled()
        return repo.connected && repo.settings.getBoolean("sync",false)
    }

    private fun authorized() = enabled() && db.rawQuery("""SELECT 1 FROM authorized_folders
        WHERE server_id=? AND folder_id=? AND profile_id=?""",arrayOf(server,folder,profile)).use { it.moveToFirst() }

    fun run() {
        if (!enabled()) return
        val session = repo.session ?: return
        session.open().use { api ->
            val caps = try { api.placeCapabilities() } catch (e: ApiFailure) {
                if (e.status==404) return
                throw e
            }
            if (caps.optInt("version")!=1) return
            folder = caps.getString("folderId")
            profile = caps.getString("profileId")
            if (!authorized()) {
                // Do not reuse a previous assignment, even if its folder ID is unchanged.
                repo.store.upsertFolders(server,emptyList())
                return
            }
            if (!caps.optBoolean("enabled")) return
            var after = db.rawQuery("""SELECT revision FROM place_cursor WHERE server=? AND folder=? AND profile=?""",
                arrayOf(server,folder,profile)).use { if (it.moveToFirst()) it.getLong(0) else 0L }
            do {
                if (!authorized()) return
                val page = api.placeChanges(after)
                require(page.getString("folderId")==folder && page.getString("profileId")==profile)
                val changes = page.getJSONArray("items")
                val next = page.getLong("next")
                val more = page.getBoolean("hasMore")
                require(changes.length()<=100 && next>=after && (!more || next>after))
                db.write {
                    if (!authorized()) throw IOException("Places authorization changed.")
                    for (i in 0 until changes.length()) apply(changes.getJSONObject(i))
                    db.execSQL("INSERT OR REPLACE INTO place_cursor VALUES(?,?,?,?)",arrayOf<Any>(server,folder,profile,next))
                }
                after = next
            } while (more)
            push(api)
        }
    }

    private fun apply(item: JSONObject) {
        val asset = item.getString("assetId")
        val revision = item.getLong("revision")
        val action = item.getString("action")
        require(action in setOf("original","manual","clear","hidden","removed","deleted","sync"))
        val point = if (item.isNull("latitude") && item.isNull("longitude")) null
            else Point(item.getDouble("latitude"),item.getDouble("longitude"))
        val name = if (item.isNull("placeName")) "" else item.getString("placeName")
        val captured = item.optLong("capturedAt",0)
        db.execSQL("INSERT OR IGNORE INTO place_media(server,folder,asset,captured) VALUES(?,?,?,?)",
            arrayOf(server,folder,asset,captured))
        db.rawQuery("""SELECT p.id,p.revision,m.action,m.lat,m.lon,m.name,m.base FROM place_media p
            LEFT JOIN place_manual m ON m.id=p.id WHERE server=? AND folder=? AND asset=?""",
            arrayOf(server,folder,asset)).use { c ->
            if (!c.moveToFirst() || c.getLong(1)>=revision) return
            val id = c.getLong(0)
            // A clear acknowledges removing the override. The resulting coordinates
            // can be the original EXIF position, even though the edit sent no point.
            val same = c.getString(2)==action && c.getString(5).orEmpty()==name &&
                (action=="clear" || (point==null && c.isNull(3)) || (point!=null && !c.isNull(3) &&
                    c.getDouble(3)==point.lat && c.getDouble(4)==point.lon))
            val initial = c.getLong(6)==0L && action=="original"
            if (same) db.execSQL("DELETE FROM place_manual WHERE id=?",arrayOf(id))
            else if (initial) db.execSQL("UPDATE place_manual SET base=? WHERE id=?",arrayOf(revision,id))
            val conflict = !c.isNull(2) && !same && !initial
            db.execSQL("""UPDATE place_media SET revision=?,remote_action=?,remote_lat=?,remote_lon=?,
                remote_name=?,remote_status=?,captured=coalesce(nullif(captured,0),?),conflict=? WHERE id=?""",
                arrayOf<Any?>(revision,action,point?.lat,point?.lon,name,item.getString("status"),captured,
                    if (conflict) 1 else 0,id))
            repo.project(id)
        }
    }

    private data class Change(val id: Long,val asset: String,val body: JSONObject)

    private fun push(api: PocketDriveApi) {
        var last = 0L
        while (authorized()) {
            val edits = db.rawQuery("""SELECT p.id,asset,revision,m.action,m.lat,m.lon,m.name,p.lat,p.lon
                FROM place_media p LEFT JOIN place_manual m ON p.id=m.id
                WHERE server=? AND folder=? AND p.id>? AND revision>0 AND conflict=0
                AND EXISTS(SELECT 1 FROM manifest r WHERE r.server=p.server AND r.folder_id=p.folder
                    AND r.asset_id=p.asset AND r.state='verified' AND r.verified>0)
                AND NOT EXISTS(SELECT 1 FROM place_excluded e WHERE e.album=p.album)
                AND (m.dirty=1 OR (p.lat IS NOT NULL AND p.seen>=? AND p.remote_lat IS NULL
                    AND remote_action IN ('original','clear') AND remote_status='none' AND m.id IS NULL))
                ORDER BY p.id LIMIT 50""",
                arrayOf(server,folder,last.toString(),repo.settings.getLong("seen",Long.MAX_VALUE).toString()))
                .rows {
                    val op = getString(3) ?: "sync"
                    val body = JSONObject().put("action",op).put("baseRevision",getLong(2))
                    if (op=="manual" || op=="sync") {
                        val ix = if (op=="manual") 4 else 7
                        body.put("latitude",getDouble(ix)).put("longitude",getDouble(ix+1))
                        if (op=="manual") body.put("placeName",getString(6))
                    }
                    Change(getLong(0),getString(1),body)
                }
            if (edits.isEmpty()) return
            for ((id,asset,body) in edits) {
                last = id
                if (!authorized()) return
                if (body.getString("action")=="sync" && (!Places.permitted(repo.app) || Places.mediaAccess(repo.app)==0 ||
                        !repo.settings.getBoolean("indexing",false))) continue
                try {
                    val ack = api.updatePlace(asset,body)
                    require(ack.getString("assetId")==asset)
                    db.write { if (authorized()) apply(ack) }
                } catch (e: ApiFailure) {
                    if (e.status!=409 && e.status!=404) throw e
                    if (body.getString("action")!="sync") db.execSQL("UPDATE place_media SET conflict=1 WHERE id=?",arrayOf(id))
                }
            }
        }
    }
}
