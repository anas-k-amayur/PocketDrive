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

class BackupEngine(private val context: Context, val store: BackupStore) {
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
                val target = Destination(serverId, activeDestId)
                var revision = store.revision(target)
                var reconcile = true
                do {
                    val page = api.manifest(revision, reconcile)
                    if (page.getString("destinationId") != target.id || !page.getBoolean("available")) break
                    val entries = page.getJSONArray("entries")
                    val next = page.getLong("nextRevision")
                    val more = page.getBoolean("hasMore")
                    if (next < revision || more && next == revision) throw IOException("Invalid Windows manifest cursor.")
                    store.merge(target, List(entries.length()) {
                        RemoteMedia.from(entries.getJSONObject(it), defaultLocationId = target.id)
                    }, next)
                    revision = next
                    reconcile = false
                } while (more)
            }
        }

        if (activeDestId.isBlank()) return
        val target = Destination(serverId, activeDestId)
        val records = store.records(target)
        val allLocations = store.locations(serverId)
        val locAvailability = allLocations.associate { it.id to it.available }
        val allReplicas = store.allReplicas(serverId)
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

            if (previous?.signature == signature && previous.status in setOf("queued", "backing_up", "failed") &&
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
                else -> if (previous != null) pending(item, "not_backed_up", hash).copy(backedAt = previous.backedAt) else continue
            }
            if (row != previous) store.save(target, row)
        }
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
            val manualQueue = existing?.status in setOf("queued", "backing_up") && existing?.automatic == false
            val row = (existing ?: pending(item, "queued")).copy(status = "queued", error = null,
                automatic = automatic && !manualQueue)
            if (row != existing) store.save(target, row)
        }
    }

    fun uploadQueue(
        session: ConnectedServer,
        media: List<LocalMedia>,
        paused: () -> Boolean,
        allowAutomatic: (LocalMedia) -> Boolean,
        update: (Progress?, BackupRecord) -> Unit,
    ) {
        val target = destination(session)
        val records = store.records(target)
        val pending = media.filter { records[it.key]?.status in setOf("queued", "backing_up") }
        session.open().use { api ->
            for (item in pending) {
                if (paused()) return
                var row = checkNotNull(records[item.key])
                if (row.automatic && !allowAutomatic(item)) continue
                if (row.signature != item.signature()) {
                    row = pending(item, "queued").copy(automatic = row.automatic)
                    store.save(target, row)
                }
                val isAutomatic = row.automatic
                val interrupted = { paused() || isAutomatic && !allowAutomatic(item) }
                try {
                    val hash = row.hash ?: digest(item, interrupted)
                    val operation = row.operation ?: UUID.randomUUID().toString()
                    row = row.copy(hash = hash, status = "backing_up", operation = operation, error = null)
                    store.save(target, row)
                    val meta = JSONObject().put("key", item.key).put("name", item.name)
                        .put("relativePath", item.relativePath).put("album", item.album).put("mimeType", item.mime)
                        .put("capturedAt", item.capturedAt).put("modifiedAt", item.modifiedAt)
                        .put("destinationId", target.id).put("operationId", operation)
                    val status = api.create(item.size, hash, meta)
                    row = row.copy(transfer = status.id, progress = status.receivedBytes)
                    store.save(target, row)
                    if (status.size != item.size || status.sha256 != hash ||
                        status.state !in setOf("uploading", "complete")) throw IOException("Unexpected Windows transfer state.")
                    if (status.state != "complete") {
                        val start = System.nanoTime()
                        update(Progress(item.name, row.progress, item.size, 0), row)
                        val buffer = ByteArray(status.chunkSize)
                        open(item).use { source ->
                            skip(source, status.receivedBytes, buffer, interrupted)
                            while (row.progress < item.size) {
                                if (interrupted()) throw Paused()
                                val count = minOf(buffer.size.toLong(), item.size - row.progress).toInt()
                                read(source, buffer, count)
                                val response = api.upload(status.id, row.progress / status.chunkSize, buffer, count)
                                val offset = row.progress + count
                                if (response.receivedBytes != offset || response.id != status.id ||
                                    response.sha256 != hash) throw IOException("Windows returned an invalid upload offset.")
                                row = row.copy(progress = offset)
                                store.save(target, row)
                                val elapsed = maxOf(0.001, (System.nanoTime() - start) / 1_000_000_000.0)
                                update(Progress(item.name, offset, item.size,
                                    ((offset - status.receivedBytes) / elapsed).toLong()), row)
                            }
                            if (source.read() != -1) throw IOException("This file changed during backup.")
                        }
                        if (interrupted()) throw Paused()
                    }
                    val complete = if (status.state == "complete") status else api.complete(status.id)
                    if (complete.id != status.id || complete.sha256 != hash || complete.size != item.size ||
                        complete.state != "complete") throw IOException("Windows could not confirm the completed backup.")
                    val now = System.currentTimeMillis()
                    row = row.copy(status = "backed_up", remoteId = complete.id,
                        backedAt = now, verifiedAt = now, transfer = null, operation = null, progress = item.size)
                    store.save(target, row)
                    store.saveReplica(RemoteReplica(
                        serverId = target.server,
                        locationId = target.id,
                        replicaId = complete.id,
                        assetId = complete.id,
                        folderId = "",
                        sha256 = hash,
                        size = item.size,
                        state = "verified",
                        backedUpAt = now,
                        verifiedAt = now,
                    ))
                } catch (_: Paused) {
                    row = row.copy(status = "queued")
                    store.save(target, row)
                    return
                } catch (error: Exception) {
                    if (error is ApiFailure && error.status == 422) {
                        runCatching { row.transfer?.let { api.cancel(it) } }
                        store.clearHash(item)
                        row = row.copy(hash = null, operation = null, transfer = null, progress = 0)
                    }
                    val retryable = error is java.net.SocketException || error is java.net.SocketTimeoutException ||
                        error is ApiFailure && error.status in setOf(409, 503, 507)
                    row = row.copy(status = if (retryable) "queued" else "failed",
                        error = error.message?.take(160) ?: "Backup failed.")
                    store.save(target, row)
                    if (retryable) throw error
                } finally {
                    update(null, row)
                }
            }
        }
    }

    fun cancel(session: ConnectedServer) {
        val target = destination(session)
        session.open().use { api ->
            for (row in store.records(target).values.filter { it.status in setOf("queued", "backing_up", "failed") }) {
                if (row.transfer != null) {
                    try {
                        api.cancel(row.transfer)
                    } catch (error: ApiFailure) {
                        if (error.status !in setOf(404, 409)) throw error
                    }
                }
                store.save(target, row.copy(status = "not_backed_up", operation = null, transfer = null,
                    progress = 0, error = null))
            }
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
