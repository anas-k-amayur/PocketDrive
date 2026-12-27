package com.pocketdrive.mobile.backup

import org.json.JSONObject

data class StorageLocation(
    val serverId: String,
    val id: String,
    val name: String,
    val kind: String = "unknown",
    val volumeLabel: String? = null,
    val lastMountPath: String? = null,
    val filesystem: String? = null,
    val available: Boolean = false,
    val health: String = if (available) "available" else "disconnected",
    val isSelected: Boolean = false,
    val capacityBytes: Long? = null,
    val freeBytes: Long? = null,
    val lastSeenAt: Long? = null,
    val replicaCount: Long = 0,
    val totalBytes: Long = 0,
) {
    fun friendlyMount(): String {
        val mount = lastMountPath?.trimEnd('\\')?.takeIf { it.isNotBlank() }
        val label = volumeLabel?.takeIf { it.isNotBlank() }
        return when {
            mount != null && label != null -> "$mount ($label)"
            mount != null -> mount
            label != null -> label
            kind == "removable_disk" -> "Removable disk"
            else -> name
        }
    }

    fun healthLabel(): String = when (health) {
        "available" -> "Available"
        "disconnected" -> "Drive disconnected"
        "folder_missing" -> "Folder missing"
        "marker_mismatch" -> "Disk marker mismatch"
        "io_error" -> "Read/write error"
        "unconfigured" -> "Not configured"
        else -> if (available) "Available" else "Unavailable"
    }

    companion object {
        fun fromLocationJson(serverId: String, json: JSONObject) = StorageLocation(
            serverId = serverId,
            id = json.getString("id"),
            name = json.optString("name", "Backup location"),
            kind = json.optString("kind", "unknown"),
            volumeLabel = json.nullableString("volumeLabel"),
            lastMountPath = json.nullableString("lastMountPath"),
            filesystem = json.nullableString("filesystem"),
            available = json.optBoolean("available", false),
            health = json.optString("health", if (json.optBoolean("available", false)) "available" else "disconnected"),
            isSelected = json.optBoolean("isSelected", false),
            capacityBytes = json.nullableLong("capacityBytes"),
            freeBytes = json.nullableLong("freeBytes"),
            lastSeenAt = json.nullableLong("lastSeenAt"),
            replicaCount = json.optLong("replicaCount", 0L),
            totalBytes = json.optLong("totalBytes", 0L),
        )

        fun fromStorageJson(serverId: String, json: JSONObject, selected: Boolean = true) = StorageLocation(
            serverId = serverId,
            id = json.getString("id"),
            name = json.optString("name", "Backup location"),
            volumeLabel = json.nullableString("volumeLabel"),
            lastMountPath = json.nullableString("lastMountPath"),
            filesystem = json.nullableString("filesystem"),
            available = json.optBoolean("available", false),
            health = json.optString("health", if (json.optBoolean("available", false)) "available" else "disconnected"),
            isSelected = selected,
            capacityBytes = json.nullableLong("capacityBytes"),
            freeBytes = json.nullableLong("freeBytes"),
            lastSeenAt = if (json.optBoolean("available", false)) System.currentTimeMillis() else null,
        )
    }
}

data class AuthorizedFolder(
    val serverId: String,
    val folderId: String,
    val profileId: String,
    val profileName: String,
    val displayName: String,
) {
    companion object {
        fun from(serverId: String, json: JSONObject) = AuthorizedFolder(
            serverId = serverId,
            folderId = json.getString("folderId"),
            profileId = json.getString("profileId"),
            profileName = json.optString("profileName", "Default Profile"),
            displayName = json.optString("displayName", "Device"),
        )
    }
}

data class RemoteReplica(
    val serverId: String,
    val locationId: String,
    val replicaId: String,
    val assetId: String,
    val folderId: String,
    val sha256: String,
    val size: Long,
    val state: String,
    val backedUpAt: Long,
    val verifiedAt: Long,
)

object BackupStatusRollup {
    /**
     * Resolves unambiguous display status across all registered storage locations.
     * - "backed_up": verified copy exists on at least one currently available location.
     * - "backed_up_offline": verified copy exists only on unavailable/disconnected location(s).
     * - "missing_on_destination": previously backed up on the currently available destination, now reported missing.
     */
    fun resolve(
        replicas: List<RemoteReplica>,
        locationAvailability: Map<String, Boolean>,
        previousStatus: String?,
        hasRemoteId: Boolean,
        signatureChanged: Boolean,
        activeDestinationAvailable: Boolean,
        activeDestinationMarkedMissing: Boolean,
    ): String {
        val verifiedReplicas = replicas.filter { it.state == "verified" }
        val hasAvailableCopy = verifiedReplicas.any { locationAvailability[it.locationId] == true }
        val hasOfflineCopy = verifiedReplicas.any { locationAvailability[it.locationId] != true }

        if (signatureChanged) {
            return if (hasAvailableCopy || hasOfflineCopy || hasRemoteId) "modified" else "not_backed_up"
        }
        if (hasAvailableCopy) return "backed_up"
        if (previousStatus in setOf("queued", "backing_up", "failed")) return previousStatus!!
        if (hasOfflineCopy) return "backed_up_offline"
        if (activeDestinationAvailable && activeDestinationMarkedMissing) return "missing_on_destination"
        if (previousStatus == "missing_on_destination" && !activeDestinationAvailable) return "missing_on_destination"
        return "not_backed_up"
    }

    fun formatCapacity(
        freeBytes: Long?,
        capacityBytes: Long?,
        available: Boolean,
        formatBytes: (Long) -> String,
    ): String {
        if (freeBytes == null || capacityBytes == null || capacityBytes <= 0L) {
            return if (available) "Capacity unavailable" else "Last seen capacity unavailable"
        }
        val text = "${formatBytes(freeBytes)} available of ${formatBytes(capacityBytes)}"
        return if (available) text else "Last seen: $text"
    }
}

data class BackupDeleteItemOutcome(
    val replicaId: String,
    val assetId: String?,
    val locationId: String,
    val status: String,
    val fileRemoved: Boolean,
    val sharedFilePreserved: Boolean,
    val alreadyAbsent: Boolean,
    val remainingReplicaCount: Int,
    val message: String,
) {
    val succeeded: Boolean get() = status == "deleted" || status == "already_deleted"
}

data class BackupDeleteResult(
    val deletedCount: Int,
    val unavailableCount: Int,
    val conflictCount: Int,
    val notFoundCount: Int,
    val failedCount: Int,
    val results: List<BackupDeleteItemOutcome>,
) {
    companion object {
        fun from(json: JSONObject): BackupDeleteResult {
            val arr = json.optJSONArray("results") ?: org.json.JSONArray()
            val items = List(arr.length()) { index ->
                val obj = arr.getJSONObject(index)
                BackupDeleteItemOutcome(
                    replicaId = obj.getString("replicaId"),
                    assetId = obj.nullableString("assetId"),
                    locationId = obj.getString("locationId"),
                    status = obj.optString("status", "failed"),
                    fileRemoved = obj.optBoolean("fileRemoved", false),
                    sharedFilePreserved = obj.optBoolean("sharedFilePreserved", false),
                    alreadyAbsent = obj.optBoolean("alreadyAbsent", false),
                    remainingReplicaCount = obj.optInt("remainingReplicaCount", 0),
                    message = obj.optString("message", ""),
                )
            }
            return BackupDeleteResult(
                deletedCount = json.optInt("deletedCount", items.count { it.succeeded }),
                unavailableCount = json.optInt("unavailableCount", items.count { it.status == "unavailable" }),
                conflictCount = json.optInt("conflictCount", items.count { it.status == "conflict" }),
                notFoundCount = json.optInt("notFoundCount", items.count { it.status == "not_found" }),
                failedCount = json.optInt("failedCount", items.count { it.status == "failed" }),
                results = items,
            )
        }
    }
}

private fun JSONObject.nullableString(key: String): String? =
    if (has(key) && !isNull(key)) optString(key).takeIf { it.isNotBlank() } else null

private fun JSONObject.nullableLong(key: String): Long? =
    if (has(key) && !isNull(key)) optLong(key) else null
