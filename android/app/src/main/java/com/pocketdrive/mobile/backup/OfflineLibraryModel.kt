package com.pocketdrive.mobile.backup

enum class LibraryItemStatus {
    AVAILABLE_ON_DRIVE,
    OFFLINE_DRIVE_DISCONNECTED,
    MISSING_ON_DRIVE,
}

data class LibraryReplicaEntry(
    val media: RemoteMedia,
    val locationName: String,
    val friendlyMount: String,
    val healthLabel: String,
    val locationAvailable: Boolean,
)

data class OfflineLibraryItem(
    val assetId: String,
    val name: String,
    val album: String,
    val relativePath: String,
    val mime: String,
    val size: Long,
    val sha256: String,
    val capturedAt: Long,
    val modifiedAt: Long,
    val status: LibraryItemStatus,
    val isLocalOnAndroid: Boolean,
    val replicas: List<LibraryReplicaEntry>,
    val primaryReplica: RemoteMedia,
    val downloadReplica: RemoteMedia?,
    val hasCachedThumbnail: Boolean,
) {
    val isVideo: Boolean get() = mime.startsWith("video/")

    fun statusBadge(): String = when (status) {
        LibraryItemStatus.AVAILABLE_ON_DRIVE -> "Available on drive"
        LibraryItemStatus.OFFLINE_DRIVE_DISCONNECTED -> "Backed up · Offline"
        LibraryItemStatus.MISSING_ON_DRIVE -> "Backup missing"
    }

    fun presenceBadge(): String = if (isLocalOnAndroid) "On Android" else "Server only"

    fun statusMessage(): String = when (status) {
        LibraryItemStatus.AVAILABLE_ON_DRIVE -> "Backup is available on a connected drive."
        LibraryItemStatus.OFFLINE_DRIVE_DISCONNECTED -> OfflineLibraryModel.DISCONNECTED_MESSAGE
        LibraryItemStatus.MISSING_ON_DRIVE -> OfflineLibraryModel.MISSING_MESSAGE
    }
}

object OfflineLibraryModel {
    const val DISCONNECTED_MESSAGE =
        "Backup storage is currently disconnected. Connect the backup drive to view or restore the original media."
    const val MISSING_MESSAGE =
        "Backup file is missing from the connected backup storage. Verify the backup drive; restore is unavailable."

    private val hex64 = Regex("[0-9a-f]{64}")

    fun build(
        manifestEntries: List<RemoteMedia>,
        locations: Map<String, StorageLocation>,
        serverConnected: Boolean,
        localRemoteIds: Set<String>,
        localHashesAndSizes: Set<Pair<String, Long>>,
        hasCachedThumbnail: (String) -> Boolean,
    ): List<OfflineLibraryItem> {
        val activeEntries = manifestEntries.filter { it.state == "verified" || it.state == "missing" }
        val grouped = activeEntries.groupBy { it.assetId.ifBlank { it.id } }

        return grouped.map { (assetId, rawReplicas) ->
            val replicaEntries = rawReplicas.map { rep ->
                val loc = locations[rep.locationId]
                val locAvailable = serverConnected && loc?.available == true
                val name = loc?.name ?: rep.locationName.ifBlank { "Storage ${rep.locationId.take(8)}" }
                val friendly = loc?.friendlyMount() ?: name
                val health = if (!serverConnected) "Server offline" else (loc?.healthLabel() ?: "Drive disconnected")
                LibraryReplicaEntry(
                    media = rep,
                    locationName = name,
                    friendlyMount = friendly,
                    healthLabel = health,
                    locationAvailable = locAvailable,
                )
            }.sortedWith(
                compareByDescending<LibraryReplicaEntry> { it.media.state == "verified" && it.locationAvailable }
                    .thenByDescending { it.media.state == "verified" }
                    .thenByDescending { it.media.backedUp },
            )

            val liveVerified = replicaEntries.firstOrNull { it.media.state == "verified" && it.locationAvailable }
            val anyVerified = replicaEntries.firstOrNull { it.media.state == "verified" }
            val status = when {
                liveVerified != null -> LibraryItemStatus.AVAILABLE_ON_DRIVE
                anyVerified != null -> LibraryItemStatus.OFFLINE_DRIVE_DISCONNECTED
                else -> LibraryItemStatus.MISSING_ON_DRIVE
            }
            val primary = (liveVerified ?: anyVerified ?: replicaEntries.first()).media
            val isLocal = replicaEntries.any { it.media.id in localRemoteIds } ||
                (primary.hash.isNotBlank() && (primary.hash to primary.size) in localHashesAndSizes)

            OfflineLibraryItem(
                assetId = assetId,
                name = primary.name,
                album = primary.album,
                relativePath = primary.path,
                mime = primary.mime,
                size = primary.size,
                sha256 = primary.hash,
                capturedAt = primary.captured,
                modifiedAt = primary.modified,
                status = status,
                isLocalOnAndroid = isLocal,
                replicas = replicaEntries,
                primaryReplica = primary,
                downloadReplica = liveVerified?.media,
                hasCachedThumbnail = hasCachedThumbnail(primary.hash),
            )
        }.sortedWith(compareByDescending<OfflineLibraryItem> { it.capturedAt }.thenBy { it.name.lowercase() })
    }

    fun resolveRestoreRelativePath(originalRelativePath: String, mimeType: String): String {
        val isVideo = mimeType.startsWith("video/")
        val fallback = if (isVideo) "Movies/PocketDrive" else "Pictures/PocketDrive"
        val normalized = originalRelativePath.replace('\\', '/').trim('/')
        if (normalized.isEmpty()) return fallback
        val segments = normalized.split('/')
        if (segments.any { it.isBlank() || it == "." || it == ".." }) return fallback
        val top = segments.first()
        val allowed = if (isVideo) top.equals("DCIM", ignoreCase = true) || top.equals("Movies", ignoreCase = true)
        else top.equals("DCIM", ignoreCase = true) || top.equals("Pictures", ignoreCase = true)
        return if (allowed) segments.joinToString("/") else fallback
    }

    /**
     * Verifies restored file digest when a valid 64-char SHA-256 hash is available.
     * Returns true if valid or unavailable; false if expected hash is present and mismatches.
     */
    fun verifySha256OrNull(expectedHash: String?, actualHash: String): Boolean {
        val expected = expectedHash?.trim()?.lowercase().orEmpty()
        if (expected.isEmpty() || !expected.matches(hex64)) return true
        return expected == actualHash.trim().lowercase()
    }
}
