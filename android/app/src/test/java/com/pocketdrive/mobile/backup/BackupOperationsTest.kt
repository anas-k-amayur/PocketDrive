package com.pocketdrive.mobile.backup

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class BackupOperationsTest {
    private val sha = "a".repeat(64)

    private fun loc(id: String, name: String, available: Boolean) = StorageLocation(
        serverId = "srv",
        id = id,
        name = name,
        available = available,
        health = if (available) "available" else "disconnected",
    )

    private fun rep(id: String, assetId: String, locId: String, state: String = "verified", size: Long = 100) = RemoteMedia(
        id = id, key = "ext:1", name = "photo.jpg", path = "DCIM/Camera/", album = "Camera",
        mime = "image/jpeg", captured = 1000L, modified = 1000L, size = size, hash = sha,
        backedUp = 1000L, verified = 1000L, state = state, locationId = locId, assetId = assetId,
    )

    @Test fun plansSingleAndMultipleBackupDeletionsWithoutTouchingOriginals() {
        val locX = loc("locX", "Drive X", available = true)
        val items = listOf(
            DeletableItemDescriptor("k1", hasLocalOriginal = true, replicas = listOf(rep("r1", "a1", "locX"))),
            DeletableItemDescriptor("k2", hasLocalOriginal = true, replicas = listOf(rep("r2", "a2", "locX"))),
            DeletableItemDescriptor("k3", hasLocalOriginal = true, replicas = emptyList()),
        )
        val plan = BackupDeletionPlanner.plan(items, mapOf("locX" to locX), serverConnected = true)
        assertEquals(1, plan.buckets.size)
        assertEquals(2, plan.totalDistinctReplicas)
        assertEquals(1, plan.unbackedSelectedCount)
        assertEquals(0, plan.backupOnlyCount)
        assertEquals(listOf("r1" to "locX", "r2" to "locX"), plan.targetsForLocations(setOf("locX")))
    }

    @Test fun refusesDisconnectedLocationAndIsolatesReplicasByExplicitScope() {
        val locX = loc("locX", "Drive X", available = true)
        val locY = loc("locY", "Drive Y", available = false)
        val items = listOf(
            DeletableItemDescriptor(
                "k1",
                hasLocalOriginal = false,
                replicas = listOf(rep("rX", "a1", "locX"), rep("rY", "a1", "locY")),
            ),
        )
        val plan = BackupDeletionPlanner.plan(items, mapOf("locX" to locX, "locY" to locY), serverConnected = true)
        assertEquals(1, plan.backupOnlyCount)
        assertEquals(2, plan.buckets.size)
        assertTrue(plan.buckets.single { it.locationId == "locX" }.available)
        assertFalse(plan.buckets.single { it.locationId == "locY" }.available)
        // Selecting both still excludes unavailable locY!
        assertEquals(listOf("rX" to "locX"), plan.targetsForLocations(setOf("locX", "locY")))
        assertTrue(plan.hasUnselectedBackupLocation(setOf("locX")))
    }

    @Test fun blocksAllDeletionsWhenWindowsServerIsOffline() {
        val locX = loc("locX", "Drive X", available = true)
        val items = listOf(DeletableItemDescriptor("k1", true, listOf(rep("r1", "a1", "locX"))))
        val plan = BackupDeletionPlanner.plan(items, mapOf("locX" to locX), serverConnected = false)
        assertFalse(plan.hasAvailableTarget)
        assertTrue(plan.targetsForLocations(setOf("locX")).isEmpty())
    }

    @Test fun parsesDeleteOutcomesWithoutTreatingUnavailableAsSuccess() {
        val json = JSONObject("""
            {
              "deletedCount": 1, "unavailableCount": 1, "conflictCount": 1, "notFoundCount": 0, "failedCount": 1,
              "results": [
                {"replicaId": "r1", "assetId": "a1", "locationId": "x", "status": "deleted", "fileRemoved": true, "sharedFilePreserved": false, "alreadyAbsent": false, "remainingReplicaCount": 0, "message": "ok"},
                {"replicaId": "r2", "assetId": "a2", "locationId": "y", "status": "unavailable", "fileRemoved": false, "sharedFilePreserved": false, "alreadyAbsent": false, "remainingReplicaCount": 1, "message": "offline"},
                {"replicaId": "r3", "assetId": "a3", "locationId": "x", "status": "conflict", "fileRemoved": false, "sharedFilePreserved": false, "alreadyAbsent": false, "remainingReplicaCount": 1, "message": "busy"},
                {"replicaId": "r4", "assetId": "a4", "locationId": "x", "status": "failed", "fileRemoved": false, "sharedFilePreserved": false, "alreadyAbsent": false, "remainingReplicaCount": 1, "message": "io"}
              ]
            }
        """)
        val parsed = BackupDeleteResult.from(json)
        assertEquals(1, parsed.deletedCount)
        assertEquals(1, parsed.unavailableCount)
        assertEquals(1, parsed.conflictCount)
        assertEquals(1, parsed.failedCount)
        assertEquals(1, parsed.results.count { it.succeeded })
    }
}
