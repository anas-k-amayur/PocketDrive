package com.pocketdrive.mobile.backup

import com.pocketdrive.mobile.gallery.FolderSelectionState
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class FolderSelectionAndLibraryTest {
    private val sha1 = "a".repeat(64)
    private val sha2 = "b".repeat(64)

    @Test fun excludesFolderFromBackupNowAndAutomaticBackupAndReIncludesLater() {
        val candidates = listOf(
            BackupCandidate("c1", "cam", "Camera", 100, "not_backed_up"),
            BackupCandidate("s1", "scr", "Screenshots", 50, "not_backed_up"),
            BackupCandidate("s2", "scr", "Screenshots", 50, "backed_up"),
            BackupCandidate("f1", "cam", "Camera", 80, "failed"),
        )
        val excluded = setOf("scr")
        val isIncluded: (String) -> Boolean = { it !in excluded }

        // Backup Now skips excluded folder ('scr') and already backed_up items.
        assertEquals(listOf("c1", "f1"), BackupSelectionPolicy.eligibleForBackupNow(candidates, isIncluded))
        // Automatic backup skips excluded folder ('scr') AND 'failed' items.
        assertEquals(listOf("c1"), BackupSelectionPolicy.eligibleForAutomaticBackup(candidates, isIncluded))
        // Offline copy also respects exclusions.
        val offlineList = listOf(
            BackupCandidate("o1", "scr", "Screenshots", 40, "backed_up_offline"),
            BackupCandidate("o2", "cam", "Camera", 40, "backed_up_offline"),
        )
        assertEquals(listOf("o2"), BackupSelectionPolicy.eligibleForOfflineCopy(offlineList, isIncluded))

        // Re-including 'scr' makes pending 's1' eligible while 's2' remains backed up.
        assertEquals(listOf("c1", "s1", "f1"), BackupSelectionPolicy.eligibleForBackupNow(candidates) { true })
    }

    @Test fun folderBackupScopesToFolderAndRejectsExcludedFolders() {
        val camItems = listOf(
            BackupCandidate("c1", "cam", "Camera", 100, "backed_up"),
            BackupCandidate("c2", "cam", "Camera", 200, "not_backed_up"),
        )
        val excludedPlan = BackupSelectionPolicy.planFolderBackup("scr", "Screenshots", emptyList()) { it != "scr" }
        assertTrue(excludedPlan is FolderBackupPlan.Excluded)

        val ready = BackupSelectionPolicy.planFolderBackup("cam", "Camera", camItems) { true } as FolderBackupPlan.Ready
        assertEquals(2, ready.totalCount)
        assertEquals(1, ready.backedUpCount)
        assertEquals(listOf("c2"), ready.pendingKeys)
        assertEquals(200L, ready.pendingBytes)

        // Bulk selection inside an excluded folder flags the folder explicitly.
        val bulk = BackupSelectionPolicy.validateBulkBackup(
            listOf(BackupCandidate("s1", "scr", "Screenshots", 50, "not_backed_up")),
            isFolderIncluded = { it != "scr" },
        )
        assertTrue(bulk.eligibleKeys.isEmpty())
        assertEquals(listOf("scr" to "Screenshots"), bulk.excludedFolders)

        // Resuming an interrupted folder backup restricts to scope keys and honors exclusion.
        assertTrue(BackupSelectionPolicy.shouldResumeItem("cam", "c2", setOf("c2")) { true })
        assertFalse(BackupSelectionPolicy.shouldResumeItem("scr", "s1", setOf("c2")) { true })
        assertFalse(BackupSelectionPolicy.shouldResumeItem("cam", "c2", setOf("c2")) { false })
    }

    @Test fun selectAllDeselectAllAndFolderSwitchResetWorkSafely() {
        val state = FolderSelectionState()
        state.onFolderChanged("cam")
        state.enterSelectionMode()
        state.selectAll(listOf("c1", "c2", "c3"))
        assertEquals(3, state.count)
        assertEquals("3 of 3 selected", state.countLabel(3, inFolder = true))

        state.deselectAll()
        assertEquals(0, state.count)
        assertTrue(state.isActive)

        state.selectAll(listOf("c1", "c2"))
        // Navigating to a different folder clears selection & exits selection mode.
        state.onFolderChanged("trips")
        assertEquals(0, state.count)
        assertFalse(state.isActive)
    }

    @Test fun offlineLibraryRetainsDeletedOriginalsAndSeparatesDisconnectedFromMissing() {
        val locX = StorageLocation("srv", "locX", "Drive X", available = true, health = "available")
        val locY = StorageLocation("srv", "locY", "Drive Y", available = false, health = "disconnected")

        val manifest = listOf(
            // Deleted on Android, verified on connected Drive X.
            RemoteMedia("r1", "ext:1", "avail.jpg", "DCIM/Camera/", "Camera", "image/jpeg", 300, 300, 100, sha1, 300, 300, "verified", locationId = "locX", assetId = "a1"),
            // Deleted on Android, verified ONLY on disconnected Drive Y (Drive X IS connected -> must NOT lie!).
            RemoteMedia("r2", "ext:2", "offline.jpg", "DCIM/Trips/", "Trips", "image/jpeg", 200, 200, 120, sha2, 200, 200, "verified", locationId = "locY", assetId = "a2"),
            // Missing on connected Drive X.
            RemoteMedia("r3", "ext:3", "missing.jpg", "DCIM/Camera/", "Camera", "image/jpeg", 100, 100, 140, "c".repeat(64), 100, 100, "missing", locationId = "locX", assetId = "a3"),
            // Soft-deleted tombstone (must NOT appear in Offline Library).
            RemoteMedia("r4", "ext:4", "gone.jpg", "DCIM/Camera/", "Camera", "image/jpeg", 50, 50, 10, "d".repeat(64), 50, 50, "deleted", locationId = "locX", assetId = "a4"),
        )

        val items = OfflineLibraryModel.build(
            manifestEntries = manifest,
            locations = mapOf("locX" to locX, "locY" to locY),
            serverConnected = true,
            localRemoteIds = emptySet(),
            localHashesAndSizes = emptySet(),
            hasCachedThumbnail = { it == sha2 },
        )
        assertEquals(3, items.size)

        val avail = items.single { it.assetId == "a1" }
        assertEquals(LibraryItemStatus.AVAILABLE_ON_DRIVE, avail.status)
        assertFalse(avail.isLocalOnAndroid)
        assertNotNull(avail.downloadReplica)

        val offline = items.single { it.assetId == "a2" }
        assertEquals(LibraryItemStatus.OFFLINE_DRIVE_DISCONNECTED, offline.status)
        assertTrue(offline.hasCachedThumbnail)
        assertNull(offline.downloadReplica)
        assertEquals(
            "Backup storage is currently disconnected. Connect the backup drive to view or restore the original media.",
            offline.statusMessage(),
        )

        val missing = items.single { it.assetId == "a3" }
        assertEquals(LibraryItemStatus.MISSING_ON_DRIVE, missing.status)
        assertNull(missing.downloadReplica)
        assertEquals(OfflineLibraryModel.MISSING_MESSAGE, missing.statusMessage())
    }

    @Test fun restoreVerifiesSha256AndPreservesSafeRelativePaths() {
        assertEquals("DCIM/Camera", OfflineLibraryModel.resolveRestoreRelativePath("DCIM/Camera/", "image/jpeg"))
        assertEquals("Movies/Trips", OfflineLibraryModel.resolveRestoreRelativePath("Movies/Trips/", "video/mp4"))
        assertEquals("Pictures/PocketDrive", OfflineLibraryModel.resolveRestoreRelativePath("../evil/", "image/jpeg"))
        assertEquals("Movies/PocketDrive", OfflineLibraryModel.resolveRestoreRelativePath("Pictures/WrongType/", "video/mp4"))

        assertTrue(OfflineLibraryModel.verifySha256OrNull(sha1, sha1))
        assertFalse(OfflineLibraryModel.verifySha256OrNull(sha1, sha2))
        assertTrue(OfflineLibraryModel.verifySha256OrNull("", sha2))
    }
}
