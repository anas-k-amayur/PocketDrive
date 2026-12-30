package com.pocketdrive.mobile.backup

import android.content.Context
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import com.pocketdrive.mobile.gallery.LocalMedia
import com.pocketdrive.mobile.places.PlaceSchema
import org.json.JSONObject
import java.io.IOException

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
    val locationId: String = "",
    val assetId: String = id,
    val folderId: String = "",
    val locationName: String = "",
    val deletedAt: Long? = null,
) {
    companion object {
        fun from(json: JSONObject, defaultLocationId: String = "") = RemoteMedia(
            json.getString("id"), json.getString("key"), json.getString("name"),
            json.getString("relativePath"), json.getString("album"), json.getString("mimeType"),
            json.getLong("capturedAt"), json.getLong("modifiedAt"), json.getLong("size"),
            json.getString("sha256"), json.getLong("backedUpAt"), json.getLong("verifiedAt"), json.getString("state"),
            locationId = if (json.has("locationId") && !json.isNull("locationId"))
                json.optString("locationId", defaultLocationId).ifBlank { defaultLocationId } else defaultLocationId,
            assetId = if (json.has("assetId") && !json.isNull("assetId"))
                json.optString("assetId", json.getString("id")).ifBlank { json.getString("id") } else json.getString("id"),
            folderId = if (json.has("folderId") && !json.isNull("folderId")) json.optString("folderId", "") else "",
            locationName = if (json.has("locationName") && !json.isNull("locationName")) json.optString("locationName", "") else "",
            deletedAt = if (json.has("deletedAt") && !json.isNull("deletedAt")) json.optLong("deletedAt") else null,
        )
    }
}

fun LocalMedia.signature() = "$generation:$size:$modifiedAt:$capturedAt"

internal data class BackupScope(val folderId: String, val profileId: String)

class BackupStore(context: Context, databaseName: String? = "media-backup.db") :
    SQLiteOpenHelper(context, databaseName, null, SCHEMA_VERSION) {
    private val app = context.applicationContext
    override fun onConfigure(db: SQLiteDatabase) {
        super.onConfigure(db)
        db.enableWriteAheadLogging()
        // busy_timeout returns a row. execSQL rejects result sets on Android SQLite.
        db.rawQuery("PRAGMA busy_timeout=5000", null).use { it.moveToFirst() }
    }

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
            asset_id TEXT NOT NULL DEFAULT '', location_name TEXT NOT NULL DEFAULT '', folder_id TEXT NOT NULL DEFAULT '',
            PRIMARY KEY(server, destination, id))""")
        db.execSQL("""CREATE TABLE manifest_cursor (server TEXT NOT NULL, destination TEXT NOT NULL,
            revision INTEGER NOT NULL, PRIMARY KEY(server, destination))""")
        createV2Tables(db, includeV3Columns = true)
        PlaceSchema.statements.forEach { db.execSQL(it) }
    }

    override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) {
        db.beginTransaction()
        try {
            if (oldVersion < 2) {
                createV2Tables(db, includeV3Columns = false)
                seedV2FromV1(db)
            }
            if (oldVersion < 3) {
                db.execSQL("ALTER TABLE manifest ADD COLUMN asset_id TEXT NOT NULL DEFAULT ''")
                db.execSQL("ALTER TABLE manifest ADD COLUMN location_name TEXT NOT NULL DEFAULT ''")
                db.execSQL("ALTER TABLE manifest ADD COLUMN folder_id TEXT NOT NULL DEFAULT ''")
                db.execSQL("UPDATE manifest SET asset_id = id WHERE asset_id = ''")
                db.execSQL("ALTER TABLE remote_replicas ADD COLUMN deleted_at INTEGER")
            }
            if (oldVersion < 4) PlaceSchema.version4.forEach { db.execSQL(it) }
            if (oldVersion < 5 && newVersion >= 5) PlaceSchema.version5.forEach { db.execSQL(it) }
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    private fun createV2Tables(db: SQLiteDatabase, includeV3Columns: Boolean) {
        db.execSQL("""CREATE TABLE IF NOT EXISTS servers (
            server_id TEXT PRIMARY KEY, name TEXT NOT NULL, fingerprint TEXT NOT NULL,
            last_connected_at INTEGER NOT NULL, active_location_id TEXT)""")
        db.execSQL("""CREATE TABLE IF NOT EXISTS storage_locations (
            server_id TEXT NOT NULL, location_id TEXT NOT NULL, display_name TEXT NOT NULL,
            kind TEXT NOT NULL, volume_label TEXT, last_mount_path TEXT, filesystem TEXT,
            last_available INTEGER NOT NULL, health TEXT NOT NULL, is_selected INTEGER NOT NULL,
            last_seen_at INTEGER, capacity_bytes INTEGER, free_bytes INTEGER,
            replica_count INTEGER NOT NULL DEFAULT 0, total_bytes INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(server_id, location_id))""")
        db.execSQL("""CREATE TABLE IF NOT EXISTS authorized_folders (
            server_id TEXT NOT NULL, folder_id TEXT NOT NULL, profile_id TEXT NOT NULL,
            profile_name TEXT NOT NULL, display_name TEXT NOT NULL,
            PRIMARY KEY(server_id, folder_id))""")
        val deletedCol = if (includeV3Columns) ", deleted_at INTEGER" else ""
        db.execSQL("""CREATE TABLE IF NOT EXISTS remote_replicas (
            server_id TEXT NOT NULL, location_id TEXT NOT NULL, replica_id TEXT NOT NULL,
            asset_id TEXT NOT NULL, folder_id TEXT NOT NULL, sha256 TEXT NOT NULL,
            size INTEGER NOT NULL, state TEXT NOT NULL, backed_up_at INTEGER NOT NULL,
            verified_at INTEGER NOT NULL$deletedCol,
            PRIMARY KEY(server_id, location_id, replica_id))""")
        db.execSQL("CREATE INDEX IF NOT EXISTS idx_replicas_hash ON remote_replicas(server_id, sha256, size)")
    }

    private fun seedV2FromV1(db: SQLiteDatabase) {
        // Non-destructively preserve every previously known (server, destination) from v1 tables.
        db.execSQL("""
            INSERT OR IGNORE INTO storage_locations(
                server_id, location_id, display_name, kind, volume_label, last_mount_path, filesystem,
                last_available, health, is_selected, last_seen_at, capacity_bytes, free_bytes, replica_count, total_bytes)
            SELECT DISTINCT server, destination, 'Previous destination (' || substr(destination, 1, 8) || ')',
                'unknown', NULL, NULL, NULL, 0, 'disconnected', 0, NULL, NULL, NULL, 0, 0
            FROM (
                SELECT server, destination FROM backup
                UNION SELECT server, destination FROM manifest
                UNION SELECT server, destination FROM manifest_cursor
            )
            WHERE server <> '' AND destination <> ''
        """)
        db.execSQL("""
            INSERT OR IGNORE INTO remote_replicas(
                server_id, location_id, replica_id, asset_id, folder_id, sha256, size, state, backed_up_at, verified_at)
            SELECT server, destination, id, id, '', sha256, size, state, backed_up, verified
            FROM manifest
        """)
    }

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

    // A long content digest can outlive the assignment used when it began.
    // Guard the write in the same SQLite statement as the authorization test.
    internal fun saveReconciled(target: Destination, row: BackupRecord, scope: BackupScope?) {
        val guard = if (scope == null) "NOT EXISTS(SELECT 1 FROM authorized_folders WHERE server_id=?)"
            else "EXISTS(SELECT 1 FROM authorized_folders WHERE server_id=? AND folder_id=? AND profile_id=?)"
        writableDatabase.compileStatement(
            "INSERT OR REPLACE INTO backup SELECT ?,?,?,?,?,?,?,?,?,?,?,?,?,? WHERE $guard"
        ).use { insert ->
            insert.bindString(1, target.server)
            insert.bindString(2, target.id)
            insert.bindString(3, row.key)
            insert.bindString(4, row.signature)
            row.hash?.let { insert.bindString(5, it) }
            insert.bindString(6, row.status)
            row.remoteId?.let { insert.bindString(7, it) }
            insert.bindLong(8, row.backedAt)
            insert.bindLong(9, row.verifiedAt)
            row.operation?.let { insert.bindString(10, it) }
            row.transfer?.let { insert.bindString(11, it) }
            insert.bindLong(12, row.progress)
            row.error?.let { insert.bindString(13, it) }
            insert.bindLong(14, if (row.automatic) 1L else 0L)
            insert.bindString(15, target.server)
            if (scope != null) {
                insert.bindString(16, scope.folderId)
                insert.bindString(17, scope.profileId)
            }
            if (insert.executeInsert() < 0) throw IOException("Backup folder changed. Reconnect.")
        }
    }

    fun hasPendingTransfers(target: Destination): Boolean {
        val placeholders = BackupStatus.ACTIVE_UPLOAD_STATES.joinToString(",") { "?" }
        return readableDatabase.rawQuery(
            "SELECT COUNT(*) FROM backup WHERE server=? AND destination=? AND status IN ($placeholders)",
            arrayOf(target.server, target.id) + BackupStatus.ACTIVE_UPLOAD_STATES.toTypedArray(),
        ).use { it.moveToFirst() && it.getInt(0) > 0 }
    }

    fun hasAnyQueuedOrPaused(target: Destination): Boolean {
        val placeholders = BackupStatus.PENDING_QUEUE_STATES.joinToString(",") { "?" }
        return readableDatabase.rawQuery(
            "SELECT COUNT(*) FROM backup WHERE server=? AND destination=? AND status IN ($placeholders)",
            arrayOf(target.server, target.id) + BackupStatus.PENDING_QUEUE_STATES.toTypedArray(),
        ).use { it.moveToFirst() && it.getInt(0) > 0 }
    }

    fun pendingRecords(target: Destination): List<BackupRecord> {
        val placeholders = BackupStatus.PENDING_QUEUE_STATES.joinToString(",") { "?" }
        return readableDatabase.rawQuery(
            """SELECT media_key,signature,sha256,status,remote_id,backed_at,verified_at,operation,transfer,progress,error,automatic
                FROM backup WHERE server=? AND destination=? AND status IN ($placeholders)""",
            arrayOf(target.server, target.id) + BackupStatus.PENDING_QUEUE_STATES.toTypedArray(),
        ).use { rows ->
            buildList {
                while (rows.moveToNext()) {
                    add(BackupRecord(
                        rows.getString(0), rows.getString(1), rows.getString(2), rows.getString(3),
                        rows.getString(4), rows.getLong(5), rows.getLong(6), rows.getString(7),
                        rows.getString(8), rows.getLong(9), rows.getString(10), rows.getInt(11) != 0,
                    ))
                }
            }
        }
    }

    fun revision(target: Destination): Long = readableDatabase.rawQuery(
        "SELECT revision FROM manifest_cursor WHERE server=? AND destination=?",
        arrayOf(target.server, target.id)).use { if (it.moveToFirst()) it.getLong(0) else 0L }

    internal fun scope(server: String): BackupScope? =
        folders(server).singleOrNull()?.let { BackupScope(it.folderId, it.profileId) }

    internal fun merge(target: Destination, entries: List<RemoteMedia>, revision: Long,
                       expectedScope: BackupScope? = scope(target.server)) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            // Even an empty page advances a server/destination cursor. Ignore a
            // response begun before an authorization change, including a revoke.
            if (scope(target.server) != expectedScope) throw IOException("Backup folder changed. Reconnect.")
            entries.forEach { row ->
                val resolvedLoc = row.locationId.ifBlank { target.id }
                if (resolvedLoc != target.id || row.folderId != expectedScope?.folderId.orEmpty()) {
                    throw IOException("Unexpected backup folder or destination.")
                }
                val resolvedAsset = row.assetId.ifBlank { row.id }
                db.execSQL("INSERT OR REPLACE INTO manifest VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    arrayOf<Any>(target.server, resolvedLoc, row.id, row.key, row.name, row.path, row.album,
                        row.mime, row.captured, row.modified, row.size, row.hash, row.backedUp, row.verified, row.state,
                        resolvedAsset, row.locationName, row.folderId))
                db.execSQL("INSERT OR REPLACE INTO remote_replicas VALUES (?,?,?,?,?,?,?,?,?,?,?)",
                    arrayOf<Any?>(target.server, resolvedLoc, row.id, resolvedAsset,
                        row.folderId, row.hash, row.size, row.state, row.backedUp, row.verified, row.deletedAt))
            }
            db.execSQL("INSERT OR REPLACE INTO manifest_cursor VALUES (?,?,?)",
                arrayOf<Any>(target.server, target.id, revision))
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun manifest(target: Destination): List<RemoteMedia> = readableDatabase.rawQuery(
        """SELECT id,media_key,file_name,relative_path,album,mime,captured,modified,size,sha256,backed_up,verified,state,
            asset_id,location_name,folder_id
            FROM manifest WHERE server=? AND destination=? ORDER BY captured DESC""",
        arrayOf(target.server, target.id)).use { rows ->
        buildList {
            while (rows.moveToNext()) {
                val id = rows.getString(0)
                add(RemoteMedia(id, rows.getString(1), rows.getString(2), rows.getString(3),
                    rows.getString(4), rows.getString(5), rows.getLong(6), rows.getLong(7),
                    rows.getLong(8), rows.getString(9), rows.getLong(10), rows.getLong(11), rows.getString(12),
                    locationId = target.id,
                    assetId = rows.getString(13).ifBlank { id },
                    locationName = rows.getString(14),
                    folderId = rows.getString(15)))
            }
        }
    }

    fun allVerifiedManifest(serverId: String): List<RemoteMedia> = readableDatabase.rawQuery(
        """SELECT destination,id,media_key,file_name,relative_path,album,mime,captured,modified,size,sha256,backed_up,verified,state,
            asset_id,location_name,folder_id
            FROM manifest WHERE server=? AND state='verified' AND verified>0 ORDER BY captured DESC""",
        arrayOf(serverId)).use { rows ->
        buildList {
            while (rows.moveToNext()) {
                val id = rows.getString(1)
                add(RemoteMedia(id, rows.getString(2), rows.getString(3), rows.getString(4),
                    rows.getString(5), rows.getString(6), rows.getLong(7), rows.getLong(8),
                    rows.getLong(9), rows.getString(10), rows.getLong(11), rows.getLong(12), rows.getString(13),
                    locationId = rows.getString(0),
                    assetId = rows.getString(14).ifBlank { id },
                    locationName = rows.getString(15),
                    folderId = rows.getString(16)))
            }
        }
    }

    fun allLibraryManifest(serverId: String): List<RemoteMedia> = readableDatabase.rawQuery(
        """SELECT destination,id,media_key,file_name,relative_path,album,mime,captured,modified,size,sha256,backed_up,verified,state,
            asset_id,location_name,folder_id
            FROM manifest WHERE server=? AND (state='missing' OR (state='verified' AND verified>0)) ORDER BY captured DESC""",
        arrayOf(serverId)).use { rows ->
        buildList {
            while (rows.moveToNext()) {
                val id = rows.getString(1)
                add(RemoteMedia(id, rows.getString(2), rows.getString(3), rows.getString(4),
                    rows.getString(5), rows.getString(6), rows.getLong(7), rows.getLong(8),
                    rows.getLong(9), rows.getString(10), rows.getLong(11), rows.getLong(12), rows.getString(13),
                    locationId = rows.getString(0),
                    assetId = rows.getString(14).ifBlank { id },
                    locationName = rows.getString(15),
                    folderId = rows.getString(16)))
            }
        }
    }

    fun markReplicaDeleted(serverId: String, locationId: String, replicaId: String, deletedAt: Long = System.currentTimeMillis()) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            db.execSQL(
                "UPDATE manifest SET state='deleted' WHERE server=? AND destination=? AND id=?",
                arrayOf<Any>(serverId, locationId, replicaId),
            )
            db.execSQL(
                "UPDATE remote_replicas SET state='deleted', deleted_at=? WHERE server_id=? AND location_id=? AND replica_id=?",
                arrayOf<Any>(deletedAt, serverId, locationId, replicaId),
            )
            db.execSQL(
                """UPDATE backup SET status='not_backed_up', remote_id=NULL, backed_at=0, verified_at=0, error=NULL
                    WHERE server=? AND destination=? AND remote_id=?""",
                arrayOf<Any>(serverId, locationId, replicaId),
            )
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun markReplicaMissing(serverId: String, locationId: String, replicaId: String) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            db.execSQL(
                "UPDATE manifest SET state='missing' WHERE server=? AND destination=? AND id=?",
                arrayOf<Any>(serverId, locationId, replicaId),
            )
            db.execSQL(
                "UPDATE remote_replicas SET state='missing' WHERE server_id=? AND location_id=? AND replica_id=?",
                arrayOf<Any>(serverId, locationId, replicaId),
            )
            db.execSQL(
                """UPDATE backup SET status='missing_on_destination'
                    WHERE server=? AND destination=? AND remote_id=? AND status='backed_up'""",
                arrayOf<Any>(serverId, locationId, replicaId),
            )
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun hasAnyNonDeletedReplicaForHash(serverId: String, sha256: String): Boolean = readableDatabase.rawQuery(
        "SELECT COUNT(*) FROM remote_replicas WHERE server_id=? AND sha256=? AND state IN ('verified','missing')",
        arrayOf(serverId, sha256),
    ).use { it.moveToFirst() && it.getInt(0) > 0 }

    fun localHashesByKey(): Map<String, Pair<String, Long>> = readableDatabase.rawQuery(
        "SELECT media_key, sha256, size FROM local_media WHERE sha256 IS NOT NULL AND sha256 <> ''",
        null,
    ).use { rows ->
        buildMap {
            while (rows.moveToNext()) {
                put(rows.getString(0), rows.getString(1) to rows.getLong(2))
            }
        }
    }

    fun saveManifestEntry(serverId: String, entry: RemoteMedia) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            val resolvedAsset = entry.assetId.ifBlank { entry.id }
            val folderId = verifiedUploadFolder(serverId, entry.folderId)
            db.execSQL("INSERT OR REPLACE INTO manifest VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                arrayOf<Any>(serverId, entry.locationId, entry.id, entry.key, entry.name, entry.path, entry.album,
                    entry.mime, entry.captured, entry.modified, entry.size, entry.hash, entry.backedUp, entry.verified, entry.state,
                    resolvedAsset, entry.locationName, folderId))
            db.execSQL("INSERT OR REPLACE INTO remote_replicas VALUES (?,?,?,?,?,?,?,?,?,?,?)",
                arrayOf<Any?>(serverId, entry.locationId, entry.id, resolvedAsset,
                    folderId, entry.hash, entry.size, entry.state, entry.backedUp, entry.verified, entry.deletedAt))
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun upsertServer(serverId: String, name: String, fingerprint: String, activeLocationId: String?) {
        writableDatabase.execSQL(
            "INSERT OR REPLACE INTO servers VALUES (?,?,?,?,?)",
            arrayOf<Any?>(serverId, name, fingerprint, System.currentTimeMillis(), activeLocationId),
        )
    }

    fun upsertLocations(serverId: String, locations: List<StorageLocation>, markMissingDisconnected: Boolean = false) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            if (markMissingDisconnected) {
                db.execSQL("UPDATE storage_locations SET is_selected=0 WHERE server_id=?", arrayOf(serverId))
            }
            for (loc in locations) {
                db.execSQL(
                    "INSERT OR REPLACE INTO storage_locations VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                    arrayOf<Any?>(
                        serverId, loc.id, loc.name, loc.kind, loc.volumeLabel, loc.lastMountPath, loc.filesystem,
                        if (loc.available) 1 else 0, loc.health, if (loc.isSelected) 1 else 0,
                        loc.lastSeenAt, loc.capacityBytes, loc.freeBytes, loc.replicaCount, loc.totalBytes,
                    ),
                )
            }
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun upsertSingleLocation(loc: StorageLocation) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            if (loc.isSelected) {
                db.execSQL("UPDATE storage_locations SET is_selected=0 WHERE server_id=?", arrayOf(loc.serverId))
            }
            db.execSQL(
                "INSERT OR REPLACE INTO storage_locations VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                arrayOf<Any?>(
                    loc.serverId, loc.id, loc.name, loc.kind, loc.volumeLabel, loc.lastMountPath, loc.filesystem,
                    if (loc.available) 1 else 0, loc.health, if (loc.isSelected) 1 else 0,
                    loc.lastSeenAt, loc.capacityBytes, loc.freeBytes, loc.replicaCount, loc.totalBytes,
                ),
            )
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    fun locations(serverId: String): List<StorageLocation> = readableDatabase.rawQuery(
        """SELECT location_id,display_name,kind,volume_label,last_mount_path,filesystem,
            last_available,health,is_selected,last_seen_at,capacity_bytes,free_bytes,replica_count,total_bytes
            FROM storage_locations WHERE server_id=? ORDER BY is_selected DESC, display_name COLLATE NOCASE ASC""",
        arrayOf(serverId)).use { rows ->
        buildList {
            while (rows.moveToNext()) {
                add(StorageLocation(
                    serverId = serverId,
                    id = rows.getString(0),
                    name = rows.getString(1),
                    kind = rows.getString(2),
                    volumeLabel = if (rows.isNull(3)) null else rows.getString(3),
                    lastMountPath = if (rows.isNull(4)) null else rows.getString(4),
                    filesystem = if (rows.isNull(5)) null else rows.getString(5),
                    available = rows.getInt(6) != 0,
                    health = rows.getString(7),
                    isSelected = rows.getInt(8) != 0,
                    lastSeenAt = if (rows.isNull(9)) null else rows.getLong(9),
                    capacityBytes = if (rows.isNull(10)) null else rows.getLong(10),
                    freeBytes = if (rows.isNull(11)) null else rows.getLong(11),
                    replicaCount = rows.getLong(12),
                    totalBytes = rows.getLong(13),
                ))
            }
        }
    }

    fun upsertFolders(serverId: String, folders: List<AuthorizedFolder>) {
        val db = writableDatabase
        require(folders.size <= 1 && folders.all {
            it.serverId == serverId && it.folderId.isNotBlank() && it.profileId.isNotBlank()
        })
        val changed: Boolean
        val reset: Boolean
        db.beginTransaction()
        try {
            val previous = this.folders(serverId)
            val current = folders.singleOrNull()
            changed = previous.map { it.folderId to it.profileId } != folders.map { it.folderId to it.profileId }
            // v3–5 clients could retain rows for a previous folder even when
            // authorized_folders already contained the new assignment.
            val expected = current?.folderId.orEmpty()
            val mixed = db.rawQuery(
                """SELECT EXISTS(SELECT 1 FROM manifest WHERE server=? AND folder_id<>? AND folder_id<>'')
                     OR EXISTS(SELECT 1 FROM remote_replicas WHERE server_id=? AND folder_id<>? AND folder_id<>'')""",
                arrayOf(serverId, expected, serverId, expected),
            ).use { it.moveToFirst() && it.getInt(0) != 0 }
            reset = mixed || current == null || (changed && previous.isNotEmpty())
            val args = arrayOf(serverId)
            if (reset || changed) db.delete("manifest_cursor", "server=?", args)
            if (reset) {
                // These keys predate folder authorization. Never let an old
                // job, verified flag or cursor escape its original assignment.
                // Retain already scoped, still authorized metadata when only
                // some of the legacy rows are stale.
                if (mixed && current != null && (!changed || previous.isEmpty())) {
                    db.delete("manifest", "server=? AND folder_id<>?", arrayOf(serverId, expected))
                    db.delete("remote_replicas", "server_id=? AND folder_id<>?", arrayOf(serverId, expected))
                } else {
                    db.delete("manifest", "server=?", args)
                    db.delete("remote_replicas", "server_id=?", args)
                }
                db.delete("backup", "server=?", args)
            } else {
                // A legacy upload completion may have no folder id. Its
                // manifest entry must be reacquired before it can count.
                val unscoped = db.delete("manifest", "server=? AND folder_id=''", args) +
                    db.delete("remote_replicas", "server_id=? AND folder_id=''", args)
                if (unscoped > 0) {
                    db.delete("manifest_cursor", "server=?", args)
                    db.delete("backup", """server=? AND remote_id IS NOT NULL AND NOT EXISTS (
                        SELECT 1 FROM remote_replicas r WHERE r.server_id=backup.server
                          AND r.replica_id=backup.remote_id AND r.folder_id=?)""", arrayOf(serverId, expected))
                }
            }
            db.execSQL("DELETE FROM authorized_folders WHERE server_id=?", arrayOf(serverId))
            for (folder in folders) {
                db.execSQL("INSERT OR REPLACE INTO authorized_folders VALUES (?,?,?,?,?)",
                    arrayOf<Any>(serverId, folder.folderId, folder.profileId, folder.profileName, folder.displayName))
            }
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
        if (reset) {
            val preferences = BackupPreferences(app)
            if (preferences.server == serverId) preferences.clearPendingScope()
        }
        if (changed || reset) com.pocketdrive.mobile.places.Places.prefs(app).edit()
            .putLong("scope_version",android.os.SystemClock.elapsedRealtimeNanos()).apply()
    }

    fun folders(serverId: String): List<AuthorizedFolder> = readableDatabase.rawQuery(
        "SELECT folder_id,profile_id,profile_name,display_name FROM authorized_folders WHERE server_id=? ORDER BY profile_name,display_name",
        arrayOf(serverId)).use { rows ->
        buildList {
            while (rows.moveToNext()) {
                add(AuthorizedFolder(serverId, rows.getString(0), rows.getString(1), rows.getString(2), rows.getString(3)))
            }
        }
    }

    fun allReplicas(serverId: String): List<RemoteReplica> = readableDatabase.rawQuery(
        """SELECT location_id,replica_id,asset_id,folder_id,sha256,size,state,backed_up_at,verified_at
            FROM remote_replicas WHERE server_id=?""",
        arrayOf(serverId)).use { rows ->
        buildList {
            while (rows.moveToNext()) {
                add(RemoteReplica(serverId, rows.getString(0), rows.getString(1), rows.getString(2),
                    rows.getString(3), rows.getString(4), rows.getLong(5), rows.getString(6),
                    rows.getLong(7), rows.getLong(8)))
            }
        }
    }

    // Transfer completion predates folder-aware wire metadata. Its response
    // belongs to the authenticated folder resolved before starting the upload.
    private fun verifiedUploadFolder(serverId: String, wireFolder: String): String {
        val current = scope(serverId)?.folderId.orEmpty()
        if (wireFolder.isNotBlank() && wireFolder != current) throw IOException("Backup folder changed.")
        return current
    }

    fun saveReplica(replica: RemoteReplica) {
        val db = writableDatabase
        db.beginTransaction()
        try {
            val folderId = verifiedUploadFolder(replica.serverId, replica.folderId)
            db.execSQL(
                "INSERT OR REPLACE INTO remote_replicas VALUES (?,?,?,?,?,?,?,?,?,?,NULL)",
                arrayOf<Any>(replica.serverId, replica.locationId, replica.replicaId, replica.assetId,
                    folderId, replica.sha256, replica.size, replica.state, replica.backedUpAt, replica.verifiedAt),
            )
            db.setTransactionSuccessful()
        } finally {
            db.endTransaction()
        }
    }

    companion object {
        const val SCHEMA_VERSION = 5
    }
}
