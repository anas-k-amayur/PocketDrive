package com.pocketdrive.mobile.backup

data class BackupCandidate(
    val key: String,
    val albumKey: String,
    val albumName: String,
    val size: Long,
    val status: String,
)

sealed interface FolderBackupPlan {
    data class Excluded(val albumKey: String, val albumName: String) : FolderBackupPlan
    data class Ready(
        val albumKey: String,
        val albumName: String,
        val totalCount: Int,
        val backedUpCount: Int,
        val offlineCount: Int,
        val pendingKeys: List<String>,
        val pendingBytes: Long,
    ) : FolderBackupPlan
}

data class BulkBackupValidation(
    val eligibleKeys: List<String>,
    val excludedFolders: List<Pair<String, String>>,
)

object BackupSelectionPolicy {
    fun eligibleForBackupNow(
        candidates: List<BackupCandidate>,
        isFolderIncluded: (String) -> Boolean,
    ): List<String> = candidates
        .filter { isFolderIncluded(it.albumKey) && it.status !in setOf("backed_up", "backed_up_offline") }
        .map { it.key }

    fun eligibleForOfflineCopy(
        candidates: List<BackupCandidate>,
        isFolderIncluded: (String) -> Boolean,
    ): List<String> = candidates
        .filter { isFolderIncluded(it.albumKey) && it.status == "backed_up_offline" }
        .map { it.key }

    fun eligibleForAutomaticBackup(
        candidates: List<BackupCandidate>,
        isFolderIncluded: (String) -> Boolean,
    ): List<String> = candidates
        .filter {
            isFolderIncluded(it.albumKey) &&
                it.status !in setOf("backed_up", "backed_up_offline", "failed", BackupStatus.PAUSED)
        }
        .map { it.key }

    fun planFolderBackup(
        albumKey: String,
        albumName: String,
        folderCandidates: List<BackupCandidate>,
        isFolderIncluded: (String) -> Boolean,
    ): FolderBackupPlan {
        if (!isFolderIncluded(albumKey)) {
            return FolderBackupPlan.Excluded(albumKey, albumName)
        }
        val backedUp = folderCandidates.count { it.status == "backed_up" }
        val offline = folderCandidates.count { it.status == "backed_up_offline" }
        val pending = folderCandidates.filter { it.status !in setOf("backed_up", "backed_up_offline") }
        return FolderBackupPlan.Ready(
            albumKey = albumKey,
            albumName = albumName,
            totalCount = folderCandidates.size,
            backedUpCount = backedUp,
            offlineCount = offline,
            pendingKeys = pending.map { it.key },
            pendingBytes = pending.sumOf { it.size },
        )
    }

    fun validateBulkBackup(
        selectedCandidates: List<BackupCandidate>,
        isFolderIncluded: (String) -> Boolean,
    ): BulkBackupValidation {
        val excluded = selectedCandidates
            .filter { !isFolderIncluded(it.albumKey) }
            .distinctBy { it.albumKey }
            .map { it.albumKey to it.albumName }
        val eligible = selectedCandidates
            .filter { isFolderIncluded(it.albumKey) && it.status != "backed_up" }
            .map { it.key }
        return BulkBackupValidation(eligibleKeys = eligible, excludedFolders = excluded)
    }

    fun shouldResumeItem(
        albumKey: String,
        itemKey: String,
        scopeKeys: Set<String>?,
        isFolderIncluded: (String) -> Boolean,
    ): Boolean = isFolderIncluded(albumKey) && (scopeKeys == null || itemKey in scopeKeys)
}
