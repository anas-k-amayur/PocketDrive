package com.pocketdrive.mobile.places

import android.os.SystemClock
import com.pocketdrive.mobile.backup.BackupEngine
import com.pocketdrive.mobile.backup.signature
import com.pocketdrive.mobile.gallery.LocalMedia
import com.pocketdrive.mobile.gallery.MediaCatalog

/** All progress is durable in media-backup.db. No transaction spans content-provider or network I/O. */
internal class LocationIndex(private val repo: Places) {
    private val db get() = repo.db
    private val app = repo.app
    private val prefs = repo.settings
    private val signal = repo.signal
    private val catalog = MediaCatalog(app)
    private val reader = LocationReader(app)

    fun discover() {
        val stamp = prefs.getLong("epoch",0)
        val batch = ArrayList<LocalMedia>(128)
        val rebuild = prefs.getBoolean("rebuild",false)
        val granted = Places.permitted(app)
        if (rebuild) db.execSQL("""UPDATE place_media SET status='pending',retry_at=0,attempts=0 WHERE local_key IS NOT NULL""")
        fun flush() {
            signal?.throwIfCanceled()
            if (batch.isEmpty()) return
            db.write {
                // A verified old version remains a separate backup asset after a local replacement.
                db.compileStatement("""UPDATE place_media SET local_key=NULL,seen=NULL WHERE local_key=? AND
                    asset IS NOT NULL AND signature<>?""").use { detach ->
                    db.compileStatement("""INSERT OR IGNORE INTO place_media(local_key,signature,file_name,album,mime,
                        captured,seen) VALUES(?,?,?,?,?,?,?)""").use { insert ->
                        db.compileStatement("""UPDATE place_media SET status=CASE
                                WHEN signature<>? OR (status='denied' AND ?='1') THEN 'pending' ELSE status END,
                            captured=CASE WHEN signature<>? THEN ? ELSE captured END,
                            signature=?,seen=?,file_name=?,album=?,mime=? WHERE local_key=?""").use { update ->
                            for (item in batch) {
                                val sig = item.signature()
                                detach.bindAllArgsAsStrings(arrayOf(item.key,sig))
                                detach.execute()
                                insert.bindAllArgsAsStrings(arrayOf(item.key,sig,item.name,item.album,item.mime,
                                    item.capturedAt.toString(),stamp.toString()))
                                if (insert.executeInsert()<0) {
                                    update.bindAllArgsAsStrings(arrayOf(sig,if (granted) "1" else "0",sig,
                                        item.capturedAt.toString(),sig,stamp.toString(),item.name,item.album,item.mime,item.key))
                                    update.execute()
                                }
                            }
                        }
                    }
                }
            }
            batch.clear()
        }
        catalog.forEachMedia(signal) { batch.add(it); if (batch.size==128) flush() }
        flush()
        if (prefs.getLong("epoch",0)==stamp) {
            prefs.edit().putBoolean("rebuild",false).putLong("seen",stamp).putBoolean("scanned",true).apply()
        }
        if (!granted) db.execSQL("""UPDATE place_media SET status='denied' WHERE seen=? AND status='pending'""",
            arrayOf(stamp))
        attach()
    }

    private data class Link(val remote: Long,val local: Long,val key: String,val signature: String,val seen: Long)

    /** Pair by explicit restore record or the original source key AND verified bytes. A hash match
     * alone, including BackupEngine's content roll-up, can never establish identity here. */
    fun attach() {
        val server = repo.server
        if (server.isBlank()) return
        db.execSQL("""INSERT OR IGNORE INTO place_media(server,folder,asset,file_name,album,mime,captured)
            SELECT m.server,m.folder_id,m.asset_id,m.file_name,m.album,m.mime,m.captured FROM manifest m
            JOIN authorized_folders a ON a.server_id=m.server AND a.folder_id=m.folder_id
            WHERE m.server=? AND m.asset_id<>'' AND (m.state='missing' OR (m.state='verified' AND m.verified>0))
            AND NOT EXISTS(SELECT 1 FROM place_media p WHERE p.server=m.server AND p.folder=m.folder_id AND p.asset=m.asset_id)
            GROUP BY m.folder_id,m.asset_id""", arrayOf(server))
        db.execSQL("""UPDATE place_media SET (file_name,album,mime,captured)=(
            SELECT m.file_name,m.album,m.mime,coalesce(nullif(place_media.captured,0),m.captured)
            FROM manifest m WHERE m.server=place_media.server AND m.folder_id=place_media.folder AND
            m.asset_id=place_media.asset ORDER BY m.verified DESC LIMIT 1) WHERE server=? AND file_name IS NULL""",
            arrayOf(server))
        var last = 0L
        while (true) {
            signal?.throwIfCanceled()
            val links = db.rawQuery("""SELECT p.id,l.id,l.local_key,l.signature,l.seen FROM place_media p
                JOIN authorized_folders a ON a.server_id=p.server AND a.folder_id=p.folder
                JOIN manifest m ON p.server=m.server AND p.folder=m.folder_id AND p.asset=m.asset_id
                LEFT JOIN place_restore t ON t.server=p.server AND t.folder=p.folder AND t.asset=p.asset
                JOIN place_media l ON l.local_key=coalesce(t.local_key,m.media_key)
                JOIN local_media v ON v.media_key=l.local_key AND v.signature=l.signature
                WHERE p.server=? AND p.id>? AND p.id<>l.id AND l.asset IS NULL
                AND v.sha256=m.sha256 AND v.size=m.size AND (t.signature IS NULL OR t.signature=l.signature)
                AND m.state IN ('verified','missing') AND m.verified>0
                AND (p.local_key IS NULL OR t.local_key IS NOT NULL)
                GROUP BY p.id ORDER BY p.id LIMIT 64""",arrayOf(server,last.toString()))
                .rows { Link(getLong(0),getLong(1),getString(2),getString(3),getLong(4)) }
            if (links.isEmpty()) return
            db.write {
                for ((remote,local,key,sig,seen) in links) {
                    last = remote
                    val exists = db.rawQuery("SELECT 1 FROM place_media WHERE id=?",arrayOf(local.toString()))
                        .use { it.moveToFirst() }
                    if (!exists) continue
                    db.execSQL("INSERT OR IGNORE INTO place_member SELECT trip,? FROM place_member WHERE id=?",arrayOf(remote,local))
                    db.execSQL("DELETE FROM place_member WHERE id=?",arrayOf(local))
                    db.execSQL("""INSERT OR IGNORE INTO place_manual SELECT ?,action,lat,lon,name,dirty,base,version
                        FROM place_manual WHERE id=?""",arrayOf(remote,local))
                    db.execSQL("DELETE FROM place_manual WHERE id=?",arrayOf(local))
                    db.execSQL("""UPDATE place_media SET (status,lat,lon,altitude,accuracy,gps_time,source,utc_offset,
                        captured,indexed_at)=(SELECT status,lat,lon,altitude,accuracy,gps_time,source,utc_offset,
                        captured,indexed_at FROM place_media WHERE id=?) WHERE id=?""",arrayOf(local,remote))
                    db.execSQL("DELETE FROM place_media WHERE id=?",arrayOf(local))
                    db.execSQL("UPDATE place_media SET local_key=?,signature=?,seen=? WHERE id=?",
                        arrayOf<Any>(key,sig,seen,remote))
                    db.execSQL(PlaceSchema.checkLinkedEdit,arrayOf(remote))
                    repo.project(remote)
                }
            }
        }
    }

    private data class Job(val id: Long,val key: String,val signature: String,val attempts: Int)

    fun extract(deadline: Long): Boolean {
        if (!Places.permitted(app)) return true
        while (SystemClock.elapsedRealtime()<deadline) {
            if (BackupEngine.operations.isLocked) return false
            val jobs = db.rawQuery("""SELECT id,local_key,signature,attempts FROM place_media p
                WHERE local_key IS NOT NULL AND seen=? AND (status='pending' OR
                    (status IN ('failed','unavailable') AND attempts<5 AND retry_at<=?))
                AND NOT EXISTS(SELECT 1 FROM place_excluded e WHERE p.album=e.album) LIMIT 32""",
                arrayOf(prefs.getLong("seen",-1).toString(),System.currentTimeMillis().toString()),signal)
                .rows { Job(getLong(0),getString(1),getString(2),getInt(3)) }
            if (jobs.isEmpty()) return true
            for ((id,key,sig,attempts) in jobs) {
                signal?.throwIfCanceled()
                if (!prefs.getBoolean("indexing",false) || !Places.permitted(app)) return true
                if (BackupEngine.operations.isLocked) return false
                val item = try { catalog.find(key) } catch (_: SecurityException) { null }
                val data = if (item==null || item.signature()!=sig) Observation("unavailable")
                    else reader.read(item.uri.toString(),item.mime)
                signal?.throwIfCanceled()
                val now = System.currentTimeMillis()
                db.write {
                    if (prefs.getBoolean("indexing",false)) {
                        db.execSQL("""UPDATE place_media SET lat=?,lon=?,altitude=?,accuracy=?,gps_time=?,source=?,
                            captured=coalesce(?,captured),utc_offset=?,status=?,attempts=?,retry_at=?,indexed_at=?
                            WHERE id=? AND signature=?""", arrayOf<Any?>(data.point?.lat,data.point?.lon,data.altitude,
                            data.accuracy,data.gps,data.source,data.captured,data.offset,data.status,attempts+1,
                            now+(60000L shl attempts.coerceIn(0,5)),now,id,sig))
                        repo.project(id)
                    }
                }
            }
        }
        return false
    }
}
