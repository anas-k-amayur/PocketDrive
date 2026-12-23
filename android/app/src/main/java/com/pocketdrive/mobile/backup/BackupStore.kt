package com.pocketdrive.mobile.backup

import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import com.pocketdrive.mobile.gallery.LocalMedia
import org.json.JSONObject

data class Destination(val server: String, val id: String)

data class BackupRecord(
    val key: String, val signature: String, val hash: String?, val status: String,
    val remoteId: String?, val backedAt: Long, val verifiedAt: Long,
    val operation: String?, val transfer: String?, val progress: Long, val error: String?,
    val automatic: Boolean = false,
)

data class RemoteMedia(
    val id: String, val key: String, val name: String, val path: String, val album: String,
    val mime: String, val captured: Long, val modified: Long, val size: Long, val hash: String,
    val backedUp: Long, val verified: Long, val state: String,
) {
    companion object {
        fun from(json: JSONObject) = RemoteMedia(
            json.getString("id"), json.getString("key"), json.getString("name"),
            json.getString("relativePath"), json.getString("album"), json.getString("mimeType"),
            json.getLong("capturedAt"), json.getLong("modifiedAt"), json.getLong("size"),
            json.getString("sha256"), json.getLong("backedUpAt"), json.getLong("verifiedAt"), json.getString("state"),
        )
    }
}

fun LocalMedia.signature() = "$generation:$size:$modifiedAt:$capturedAt"

class BackupStore(context: Context) : SQLiteOpenHelper(context, "media-backup.db", null, 1) {
    override fun onCreate(db: SQLiteDatabase) {
        db.execSQL("""CREATE TABLE local_media (
            media_key TEXT PRIMARY KEY, uri TEXT NOT NULL, mime TEXT NOT NULL, file_name TEXT NOT NULL,
            album TEXT NOT NULL, relative_path TEXT NOT NULL, size INTEGER NOT NULL, captured INTEGER NOT NULL,
            modified INTEGER NOT NULL, signature TEXT NOT NULL, sha256 TEXT)""")
        db.execSQL("""CREATE TABLE backup (
            server TEXT NOT NULL, destination TEXT NOT NULL, media_key TEXT NOT NULL, signature TEXT NOT NULL,
            sha256 TEXT, status TEXT NOT NULL, remote_id TEXT, backed_at INTEGER NOT NULL, verified_at INTEGER NOT NULL,
            operation TEXT, transfer TEXT, progress INTEGER NOT NULL, error TEXT, automatic INTEGER NOT NULL,
            PRIMARY KEY(server, destination, media_key))""")
        db.execSQL("""CREATE TABLE manifest (
            server TEXT NOT NULL, destination TEXT NOT NULL, id TEXT NOT NULL, media_key TEXT NOT NULL,
            file_name TEXT NOT NULL, relative_path TEXT NOT NULL, album TEXT NOT NULL, mime TEXT NOT NULL,
            captured INTEGER NOT NULL, modified INTEGER NOT NULL, size INTEGER NOT NULL, sha256 TEXT NOT NULL,
            backed_up INTEGER NOT NULL, verified INTEGER NOT NULL, state TEXT NOT NULL,
            PRIMARY KEY(server, destination, id))""")
        db.execSQL("""CREATE TABLE manifest_cursor (server TEXT NOT NULL, destination TEXT NOT NULL,
            revision INTEGER NOT NULL, PRIMARY KEY(server, destination))""")
    }

    override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) = Unit

    fun index(media: List<LocalMedia>) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            db.compileStatement("INSERT OR IGNORE INTO local_media VALUES (?,?,?,?,?,?,?,?,?,?,NULL)").use { insert ->
                db.compileStatement("""UPDATE local_media SET uri=?,mime=?,file_name=?,album=?,relative_path=?,
                    size=?,captured=?,modified=?,sha256=CASE WHEN signature=? THEN sha256 END,signature=?
                    WHERE media_key=? AND (signature<>? OR relative_path<>? OR file_name<>?)""").use { update ->
                    for (item in media) {
                        val metadata = arrayOf(item.uri.toString(), item.mime, item.name, item.album,
                            item.relativePath, item.size.toString(), item.capturedAt.toString(), item.modifiedAt.toString())
                        val signature = item.signature()
                        insert.bindAllArgsAsStrings(arrayOf(item.key) + metadata + signature)
                        if (insert.executeInsert() < 0) {
                            update.bindAllArgsAsStrings(metadata + arrayOf(signature, signature, item.key, signature,
                                item.relativePath, item.name))
                            update.execute()
                        }
                    }
                }
            }
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun hash(item: LocalMedia): String? =
        readableDatabase.rawQuery("SELECT sha256 FROM local_media WHERE media_key=? AND signature=?",
            arrayOf(item.key, item.signature())).use { if (it.moveToFirst()) it.getString(0) else null }

    fun saveHash(item: LocalMedia, hash: String) = writableDatabase.execSQL(
        "UPDATE local_media SET sha256=? WHERE media_key=? AND signature=?", arrayOf(hash, item.key, item.signature()))

    fun clearHash(item: LocalMedia) = writableDatabase.execSQL(
        "UPDATE local_media SET sha256=NULL WHERE media_key=? AND signature=?", arrayOf(item.key, item.signature()))

    fun records(target: Destination): Map<String, BackupRecord> = readableDatabase.rawQuery(
        """SELECT media_key,signature,sha256,status,remote_id,backed_at,verified_at,operation,transfer,progress,error,automatic
            FROM backup WHERE server=? AND destination=?""", arrayOf(target.server, target.id)).use { rows ->
        buildMap {
            while (rows.moveToNext()) {
                val key = rows.getString(0)
                put(key, BackupRecord(key, rows.getString(1), rows.getString(2), rows.getString(3),
                    rows.getString(4), rows.getLong(5), rows.getLong(6), rows.getString(7),
                    rows.getString(8), rows.getLong(9), rows.getString(10), rows.getInt(11) != 0))
            }
        }
    }

    fun save(target: Destination, row: BackupRecord) = writableDatabase.execSQL(
        "INSERT OR REPLACE INTO backup VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
        arrayOf<Any?>(target.server, target.id, row.key, row.signature, row.hash, row.status, row.remoteId,
            row.backedAt, row.verifiedAt, row.operation, row.transfer, row.progress, row.error, if (row.automatic) 1 else 0))

    fun revision(target: Destination): Long = readableDatabase.rawQuery(
        "SELECT revision FROM manifest_cursor WHERE server=? AND destination=?",
        arrayOf(target.server, target.id)).use { if (it.moveToFirst()) it.getLong(0) else 0L }

    fun merge(target: Destination, entries: List<RemoteMedia>, revision: Long) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            entries.forEach { row ->
                db.execSQL("INSERT OR REPLACE INTO manifest VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    arrayOf<Any>(target.server, target.id, row.id, row.key, row.name, row.path, row.album,
                        row.mime, row.captured, row.modified, row.size, row.hash, row.backedUp, row.verified, row.state))
            }
            db.execSQL("INSERT OR REPLACE INTO manifest_cursor VALUES (?,?,?)",
                arrayOf<Any>(target.server, target.id, revision))
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun manifest(target: Destination): List<RemoteMedia> = readableDatabase.rawQuery(
        """SELECT id,media_key,file_name,relative_path,album,mime,captured,modified,size,sha256,backed_up,verified,state
            FROM manifest WHERE server=? AND destination=? ORDER BY captured DESC""",
        arrayOf(target.server, target.id)).use { rows ->
        buildList {
            while (rows.moveToNext()) {
                add(RemoteMedia(rows.getString(0), rows.getString(1), rows.getString(2), rows.getString(3),
                    rows.getString(4), rows.getString(5), rows.getLong(6), rows.getLong(7),
                    rows.getLong(8), rows.getString(9), rows.getLong(10), rows.getLong(11), rows.getString(12)))
            }
        }
    }
}
