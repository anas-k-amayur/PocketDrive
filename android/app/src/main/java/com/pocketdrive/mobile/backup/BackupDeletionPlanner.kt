package com.pocketdrive.mobile.backup

data class DeletionLocationBucket(
    val locationId: String,
    val locationName: String,
    val friendlyMount: String,
    val available: Boolean,
    val healthLabel: String,
    val targets: List<Pair<String, String>>,
    val totalBytes: Long,
    val itemCount: Int,
)

data class DeletionScopePlan(
    val buckets: List<DeletionLocationBucket>,
    val unbackedSelectedCount: Int,
    val backupOnlyCount: Int,
    val totalSelectedItems: Int,
    val totalDistinctReplicas: Int,
) {
    val hasAvailableTarget: Boolean get() = buckets.any { it.available && it.targets.isNotEmpty() }

    fun targetsForLocations(selectedLocationIds: Set<String>): List<Pair<String, String>> =
        buckets
            .filter { it.available && it.locationId in selectedLocationIds }
            .flatMap { it.targets }
            .distinct()

    fun hasUnselectedBackupLocation(selectedLocationIds: Set<String>): Boolean =
        buckets.any { it.locationId !in selectedLocationIds && it.targets.isNotEmpty() }
}

data class DeletableItemDescriptor(
    val itemKey: String,
    val hasLocalOriginal: Boolean,
    val replicas: List<RemoteMedia>,
)

object BackupDeletionPlanner {
    fun plan(
        items: List<DeletableItemDescriptor>,
        locations: Map<String, StorageLocation>,
        serverConnected: Boolean,
    ): DeletionScopePlan {
        var unbackedCount = 0
        var backupOnlyCount = 0
        val byLocation = linkedMapOf<String, MutableList<RemoteMedia>>()
        val distinctReplicas = linkedSetOf<Pair<String, String>>()

        for (item in items) {
            val nonDeleted = item.replicas.filter { it.state == "verified" || it.state == "missing" }
            if (nonDeleted.isEmpty()) {
                unbackedCount++
                continue
            }
            if (!item.hasLocalOriginal) backupOnlyCount++
            for (rep in nonDeleted) {
                if (distinctReplicas.add(rep.id to rep.locationId)) {
                    byLocation.getOrPut(rep.locationId) { mutableListOf() }.add(rep)
                }
            }
        }

        val buckets = byLocation.map { (locId, reps) ->
            val loc = locations[locId]
            val available = serverConnected && loc?.available == true
            val displayName = loc?.name ?: reps.firstOrNull()?.locationName?.ifBlank { null } ?: "Storage ${locId.take(8)}"
            val friendly = loc?.friendlyMount() ?: displayName
            val healthText = if (!serverConnected) "Windows server offline" else (loc?.healthLabel() ?: "Drive status unknown")
            DeletionLocationBucket(
                locationId = locId,
                locationName = displayName,
                friendlyMount = friendly,
                available = available,
                healthLabel = healthText,
                targets = reps.map { it.id to it.locationId },
                totalBytes = reps.sumOf { it.size },
                itemCount = reps.size,
            )
        }.sortedWith(compareByDescending<DeletionLocationBucket> { it.available }.thenBy { it.locationName.lowercase() })

        return DeletionScopePlan(
            buckets = buckets,
            unbackedSelectedCount = unbackedCount,
            backupOnlyCount = backupOnlyCount,
            totalSelectedItems = items.size,
            totalDistinctReplicas = distinctReplicas.size,
        )
    }
}
