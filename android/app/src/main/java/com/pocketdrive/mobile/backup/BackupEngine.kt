package com.pocketdrive.mobile.backup

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.provider.MediaStore
import com.pocketdrive.mobile.connection.ConnectedServer
import com.pocketdrive.mobile.gallery.LocalMedia
import com.pocketdrive.mobile.gallery.MediaCatalog
import com.pocketdrive.mobile.transport.ApiFailure
import com.pocketdrive.mobile.transport.hexDigest
import org.json.JSONObject
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.security.MessageDigest
import java.util.UUID

class BackupEngine(
    private val context: Context,
    val store: BackupStore,
    private val thumbCache: RemoteThumbnailCache = RemoteThumbnailCache(context),
) {
    val catalog = MediaCatalog(context)

    fun destination(session: ConnectedServer) = Destination(session.trusted.id, session.storage.getString("id"))

    fun reconcile(session: ConnectedServer, media: List<LocalMedia>) {
        store.index(media)
        val serverId = session.trusted.id
        val activeDestId = session.storage.optString("id")
        val activeAvailable = session.storage.optBoolean("available", false)

        store.upsertServer(serverId, session.trusted.name, session.trusted.fingerprint, activeDestId.ifBlank { null })
        if (activeDestId.isNotBlank()) {
            store.upsertSingleLocation(StorageLocation.fromStorageJson(serverId, session.storage, selected = true))
        }

        session.open().use { api ->
            // Sync full multi-location registry (graceful 404 fallback for older servers).
            syncLocations(api, serverId)
            syncFolders(api, serverId)

            if (activeAvailable && activeDestId.isNotBlank()) {
                syncLocationManifest(api, serverId, activeDestId, explicitLocationParam = false)
            }
            // Also pull incremental updates (including deletion tombstones) for other mounted drives.
            for (loc in store.locations(serverId)) {
                if (loc.id != activeDestId && loc.available) {
                    runCatching {
                        syncLocationManifest(api, serverId, loc.id, explicitLocationParam = true)
                    }.onFailure { error ->
                        if (error is ApiFailure && error.status == 404) return@onFailure
                        if (error !is IOException) throw error
                    }
                }
            }
        }

        if (activeDestId.isBlank()) return
        val target = Destination(serverId, activeDestId)
        val records = store.records(target)
        val allLocations = store.locations(serverId)
        val locAvailability = allLocations.associate { it.id to it.available }
        val allReplicas = store.allReplicas(serverId)
        val deletedReplicaIds = allReplicas.filter { it.state == "deleted" }.mapTo(hashSetOf()) { it.replicaId }
        val replicasByHash = allReplicas.groupBy { it.sha256 }
        val knownSizes = allReplicas.filter { it.state == "verified" }.mapTo(hashSetOf()) { it.size }
        val activeManifest = store.manifest(target)
        val activeVerifiedByKey = activeManifest.filter { it.state == "verified" }.groupBy { it.key }
        val activeMissingKeys = activeManifest.filter { it.state == "missing" }.mapTo(hashSetOf()) { it.key }

        for (item in media) {
            val previous = records[item.key]
            val signature = item.signature()
            val signatureChanged = previous?.remoteId != null && previous.signature != signature
            var hash = previous?.hash?.takeIf { previous.signature == signature }
            if (hash == null && item.size in knownSizes) {
                hash = runCatching { digest(item) }.getOrNull()
            }

            val matchingReplicas = hash?.let { replicasByHash[it] }
                ?.filter { it.size == item.size }
                .orEmpty()
            val activeVerifiedMatch = hash?.let { h ->
                activeVerifiedByKey[item.key]?.firstOrNull { it.hash == h && it.size == item.size }
                    ?: activeManifest.firstOrNull { it.state == "verified" && it.hash == h && it.size == item.size }
            }
            val anyVerifiedMatch = matchingReplicas.firstOrNull { it.state == "verified" && locAvailability[it.locationId] == true }
                ?: matchingReplicas.firstOrNull { it.state == "verified" }
            val activeMarkedMissing = item.key in activeMissingKeys &&
                activeVerifiedMatch == null &&
                matchingReplicas.none { it.locationId == activeDestId && it.state == "verified" }

            val resolvedStatus = BackupStatusRollup.resolve(
                replicas = matchingReplicas,
                locationAvailability = locAvailability,
                previousStatus = previous?.status,
                hasRemoteId = previous?.remoteId != null,
                signatureChanged = signatureChanged,
                activeDestinationAvailable = activeAvailable,
                activeDestinationMarkedMissing = activeMarkedMissing,
            )

            if (previous?.signature == signature && previous.status in BackupStatus.PRESERVED_DURING_RECONCILE &&
                resolvedStatus != "backed_up") {
                continue
            }

            val row = when (resolvedStatus) {
                "backed_up" -> {
                    val m = activeVerifiedMatch
                    BackupRecord(
                        item.key, signature, hash, "backed_up",
                        m?.id ?: anyVerifiedMatch?.replicaId,
                        m?.backedUp ?: anyVerifiedMatch?.backedUpAt ?: 0L,
                        m?.verified ?: anyVerifiedMatch?.verifiedAt ?: 0L,
                        null, null, item.size, null,
                    )
                }
                "backed_up_offline" -> {
                    val off = anyVerifiedMatch
                    BackupRecord(
                        item.key, signature, hash, "backed_up_offline",
                        off?.replicaId ?: previous?.remoteId,
                        off?.backedUpAt ?: previous?.backedAt ?: 0L,
                        off?.verifiedAt ?: previous?.verifiedAt ?: 0L,
                        null, null, item.size, null,
                    )
                }
                "missing_on_destination" -> pending(item, "missing_on_destination", hash)
                    .copy(backedAt = previous?.backedAt ?: 0L)
                "modified" -> pending(item, "modified", hash)
                    .copy(backedAt = previous?.backedAt ?: 0L)
                else -> if (previous != null) {
                    val wasDeleted = previous.remoteId != null && previous.remoteId in deletedReplicaIds
                    pending(item, "not_backed_up", hash).copy(backedAt = if (wasDeleted) 0L else previous.backedAt)
                } else continue
            }
            if (row != previous) store.save(target, row)
        }
    }

    private fun syncLocationManifest(
        api: com.pocketdrive.mobile.transport.PocketDriveApi,
        serverId: String,
        locationId: String,
        explicitLocationParam: Boolean,
    ) {
        val target = Destination(serverId, locationId)
        var revision = store.revision(target)
        var reconcile = true
        do {
            val page = api.manifest(revision, reconcile, if (explicitLocationParam) locationId else null)
            if (page.getString("destinationId") != target.id || !page.getBoolean("available")) break
            val entries = page.getJSONArray("entries")
            val next = page.getLong("nextRevision")
            val more = page.getBoolean("hasMore")
            if (next < revision || more && next == revision) throw IOException("Invalid Windows manifest cursor.")
            val parsed = List(entries.length()) {
                RemoteMedia.from(entries.getJSONObject(it), defaultLocationId = target.id)
            }
            store.merge(target, parsed, next)
            for (entry in parsed) {
                if (entry.state == "deleted") {
                    store.markReplicaDeleted(serverId, entry.locationId.ifBlank { target.id }, entry.id, entry.deletedAt ?: System.currentTimeMillis())
                }
            }
            revision = next
            reconcile = false
        } while (more)
    }

    private fun syncLocations(api: com.pocketdrive.mobile.transport.PocketDriveApi, serverId: String) {
        try {
            val collected = mutableListOf<StorageLocation>()
            var offset = 0
            do {
                val page = api.locations(offset = offset, limit = 30)
                val array = page.getJSONArray("locations")
                for (i in 0 until array.length()) {
                    collected.add(StorageLocation.fromLocationJson(serverId, array.getJSONObject(i)))
                }
                val hasMore = page.optBoolean("hasMore", false)
                offset += array.length()
            } while (hasMore && array.length() > 0)
            if (collected.isNotEmpty()) {
                store.upsertLocations(serverId, collected, markMissingDisconnected = true)
            }
        } catch (error: ApiFailure) {
            if (error.status != 404) throw error
        }
    }

    private fun syncFolders(api: com.pocketdrive.mobile.transport.PocketDriveApi, serverId: String) {
        try {
            val collected = mutableListOf<AuthorizedFolder>()
            var offset = 0
            do {
                val page = api.folders(offset = offset, limit = 30)
                val array = page.getJSONArray("folders")
                for (i in 0 until array.length()) {
                    collected.add(AuthorizedFolder.from(serverId, array.getJSONObject(i)))
                }
                val hasMore = page.optBoolean("hasMore", false)
                offset += array.length()
            } while (hasMore && array.length() > 0)
            store.upsertFolders(serverId, collected)
        } catch (error: ApiFailure) {
            if (error.status != 404) throw error
        }
    }

    data class Progress(val name: String, val bytes: Long, val size: Long, val bytesPerSecond: Long)

    fun queue(target: Destination, items: List<LocalMedia>, automatic: Boolean = false) {
        val records = store.records(target)
        for (item in items) {
            val existing = records[item.key]?.takeIf { it.signature == item.signature() }
            if (existing?.status == "backed_up") continue
            // Automatic backup never re-uploads items already backed up on a disconnected location.
            if (automatic && existing?.status == "backed_up_offline") continue
            val manualQueue = existing?.status in BackupStatus.PENDING_QUEUE_STATES && existing?.automatic == false
            val row = (existing ?: pending(item, BackupStatus.QUEUED)).copy(status = BackupStatus.QUEUED, error = null,
                automatic = automatic && !manualQueue)
            if (row != existing) store.save(target, row)
        }
    }

    fun uploadQueue(
        session: ConnectedServer,
        media: List<LocalMedia>,
        paused: () -> Boolean,
        allowAutomatic: (LocalMedia) -> Boolean,
        allowFolder: (LocalMedia) -> Boolean = { true },
        scopeFilter: (LocalMedia) -> Boolean = { true },
        update: (Progress?, BackupRecord) -> Unit,
    ) {
        val target = destination(session)
        val localByKey = media.associateBy { it.key }
        val uploadItems = media.map { it.toUploadItem() }
        val control = TransferControl()
        var lastError: Throwable? = null
        val bridgeSession = object : TransferServerSession {
            override val serverId: String get() = session.trusted.id
            override val destinationId: String get() = target.id
            override val destinationName: String get() = session.storage.optString("name", "Windows backup drive")
            override val destinationAvailable: Boolean get() = session.storage.optBoolean("available", false)
            override fun openClient(): TransferClient = session.open()
        }
        val bridgeStore = object : UploadRecordStore {
            override fun records(): Map<String, BackupRecord> = store.records(target)
            override fun record(key: String): BackupRecord? = store.records(target)[key]
            override fun save(row: BackupRecord) { store.save(target, row) }
            override fun cachedHash(item: UploadItem): String? = localByKey[item.key]?.let(store::hash)
            override fun saveHash(item: UploadItem, hash: String) { localByKey[item.key]?.let { store.saveHash(it, hash) } }
            override fun clearHash(item: UploadItem) { localByKey[item.key]?.let { store.clearHash(it) } }
            override fun onUploadVerified(
                session: TransferServerSession,
                item: UploadItem,
                status: com.pocketdrive.mobile.transport.TransferStatus,
                hash: String,
                nowMs: Long,
            ) {
                store.saveReplica(RemoteReplica(
                    serverId = target.server,
                    locationId = target.id,
                    replicaId = status.id,
                    assetId = status.id,
                    folderId = "",
                    sha256 = hash,
                    size = item.size,
                    state = "verified",
                    backedUpAt = nowMs,
                    verifiedAt = nowMs,
                ))
                store.saveManifestEntry(
                    target.server,
                    RemoteMedia(
                        id = status.id,
                        key = item.key,
                        name = item.name,
                        path = item.relativePath,
                        album = item.album,
                        mime = item.mime,
                        captured = item.capturedAt,
                        modified = item.modifiedAt,
                        size = item.size,
                        hash = hash,
                        backedUp = nowMs,
                        verified = nowMs,
                        state = "verified",
                        locationId = target.id,
                        assetId = status.id,
                        locationName = bridgeSession.destinationName,
                    ),
                )
                localByKey[item.key]?.let { cacheLocalThumbnail(it, hash) }
            }
        }
        var lastRow: BackupRecord? = null
        val coordinator = ResumableUploadCoordinator(maxActiveWaitMs = 0L)
        val result = coordinator.run(
            initialSession = bridgeSession,
            connect = { throw IOException("Reconnect is handled by caller.") },
            recordStoreFor = { bridgeStore },
            listMedia = { uploadItems },
            openStream = { item ->
                val mediaItem = localByKey[item.key] ?: throw IOException("This media is unavailable.")
                openOriginalStream(mediaItem)
            },
            validateItemStillMatches = { item ->
                catalog.find(item.key)?.let { it.toUploadItem().signature == item.signature } == true
            },
            allowAutomatic = { item -> localByKey[item.key]?.let(allowAutomatic) == true },
            allowFolder = { item -> localByKey[item.key]?.let(allowFolder) == true },
            scopeFilter = { item -> localByKey[item.key]?.let(scopeFilter) == true },
            control = control,
            externalStop = paused,
            onSnapshot = { snap ->
                val row = lastRow ?: return@run
                val prog = if (snap.isRunning && snap.currentFileName != null) {
                    Progress(snap.currentFileName, snap.currentBytes, snap.currentFileSize, snap.bytesPerSecond)
                } else null
                update(prog, row)
            },
            onRecordUpdated = { row ->
                lastRow = row
                if (row.status !in BackupStatus.IN_FLIGHT_DISPLAY_STATES) {
                    update(null, row)
                }
            },
        )
        if (result.outcome == UploadRunOutcome.HANDOFF_TO_BACKGROUND && !paused()) {
            lastError = IOException(result.errorMessage ?: "Transfer interrupted.")
            throw lastError
        }
    }

    fun deleteBackups(session: ConnectedServer, targets: List<Pair<String, String>>): BackupDeleteResult {
        val serverId = session.trusted.id
        val responseJson = session.open().use { api -> api.deleteBackups(targets) }
        val result = BackupDeleteResult.from(responseJson)
        val affectedHashes = hashSetOf<String>()
        val existingManifestByReplica = store.allLibraryManifest(serverId).associateBy { it.locationId to it.id }

        for (item in result.results) {
            if (!item.succeeded) continue
            existingManifestByReplica[item.locationId to item.replicaId]?.hash?.let { affectedHashes.add(it) }
            store.markReplicaDeleted(serverId, item.locationId, item.replicaId)
        }

        for (sha in affectedHashes) {
            if (!store.hasAnyNonDeletedReplicaForHash(serverId, sha)) {
                thumbCache.delete(sha)
            }
        }
        return result
    }

    fun markReplicaMissing(serverId: String, locationId: String, replicaId: String) {
        store.markReplicaMissing(serverId, locationId, replicaId)
    }

    fun cacheLocalThumbnail(item: LocalMedia, sha256: String) {
        if (thumbCache.exists(sha256)) return
        runCatching {
            val bitmap = context.contentResolver.loadThumbnail(item.uri, android.util.Size(256, 256), null)
            try {
                val out = java.io.ByteArrayOutputStream()
                if (bitmap.compress(android.graphics.Bitmap.CompressFormat.JPEG, 80, out)) {
                    thumbCache.save(sha256, out.toByteArray())
                }
            } finally {
                bitmap.recycle()
            }
        }
    }

    fun cancel(session: ConnectedServer) {
        val target = destination(session)
        session.open().use { api ->
            for (row in store.records(target).values.filter { it.status in BackupStatus.PRESERVED_DURING_RECONCILE }) {
                if (row.transfer != null) {
                    try {
                        api.cancel(row.transfer)
                    } catch (error: ApiFailure) {
                        if (error.status !in setOf(404, 409)) throw error
                    }
                }
                store.save(target, row.copy(status = BackupStatus.NOT_BACKED_UP, operation = null, transfer = null,
                    progress = 0, error = null))
            }
        }
    }

    fun cancelLocalOnly(target: Destination) {
        for (row in store.records(target).values.filter { it.status in BackupStatus.PRESERVED_DURING_RECONCILE }) {
            store.save(target, row.copy(status = BackupStatus.NOT_BACKED_UP, operation = null, transfer = null,
                progress = 0, error = null))
        }
    }

    fun digest(item: LocalMedia, paused: () -> Boolean = { false }, fresh: Boolean = false): String {
        if (!fresh) store.hash(item)?.let { return it }
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(128 * 1024)
        var size = 0L
        open(item).use { source ->
            while (true) {
                if (paused()) throw Paused()
                val count = source.read(buffer)
                if (count < 0) break
                digest.update(buffer, 0, count)
                size += count
            }
        }
        if (size != item.size || catalog.find(item.key)?.signature() != item.signature()) {
            throw IOException("This file changed or became unavailable during backup.")
        }
        return digest.digest().hexDigest().also { store.saveHash(item, it) }
    }

    fun openOriginalStream(item: LocalMedia): InputStream = open(item)

    private fun open(item: LocalMedia): InputStream {
        if (context.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) != PackageManager.PERMISSION_GRANTED) {
            throw IOException("Allow access to media location metadata to back up original bytes.")
        }
        val resolver = context.contentResolver
        val input = if (Build.VERSION.SDK_INT >= 31) {
            val options = Bundle().apply { putBoolean(MediaStore.EXTRA_ACCEPT_ORIGINAL_MEDIA_FORMAT, true) }
            resolver.openTypedAssetFileDescriptor(item.originalUri, "*/*", options)?.createInputStream()
        } else resolver.openInputStream(item.originalUri)
        return input ?: throw IOException("This media is unavailable.")
    }

    private fun skip(source: InputStream, count: Long, buffer: ByteArray, paused: () -> Boolean) {
        var remaining = count
        while (remaining > 0) {
            if (paused()) throw Paused()
            val skipped = source.skip(remaining)
            if (skipped > 0) {
                remaining -= skipped
            } else {
                val length = minOf(remaining, buffer.size.toLong()).toInt()
                read(source, buffer, length)
                remaining -= length
            }
        }
    }

    private fun read(source: InputStream, buffer: ByteArray, length: Int) {
        var written = 0
        while (written < length) {
            val count = source.read(buffer, written, length - written)
            if (count < 0) throw EOFException("This file changed during backup.")
            written += count
        }
    }

    private fun pending(item: LocalMedia, status: String, hash: String? = null) =
        BackupRecord(item.key, item.signature(), hash, status, null, 0, 0, null, null, 0, null)

    private class Paused : IOException()

    companion object {
        val operations = java.util.concurrent.locks.ReentrantLock()
    }
}
