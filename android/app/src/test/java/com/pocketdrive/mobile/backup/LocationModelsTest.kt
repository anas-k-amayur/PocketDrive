package com.pocketdrive.mobile.backup

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class LocationModelsTest {
    private val sha = "a".repeat(64)

    @Test fun resolvesBackedUpWhenAnyLocationIsAvailable() {
        val replicas = listOf(
            RemoteReplica("srv", "locX", "r1", "a1", "f1", sha, 100, "verified", 10, 10),
            RemoteReplica("srv", "locY", "r2", "a1", "f1", sha, 100, "verified", 20, 20),
        )
        val status = BackupStatusRollup.resolve(
            replicas = replicas,
            locationAvailability = mapOf("locX" to false, "locY" to true),
            previousStatus = "backed_up_offline",
            hasRemoteId = true,
            signatureChanged = false,
            activeDestinationAvailable = true,
            activeDestinationMarkedMissing = false,
        )
        assertEquals("backed_up", status)
    }

    @Test fun resolvesBackedUpOfflineWhenAllVerifiedLocationsAreDisconnected() {
        val replicas = listOf(
            RemoteReplica("srv", "locX", "r1", "a1", "f1", sha, 100, "verified", 10, 10),
        )
        val status = BackupStatusRollup.resolve(
            replicas = replicas,
            locationAvailability = mapOf("locX" to false, "locY" to true),
            previousStatus = null,
            hasRemoteId = false,
            signatureChanged = false,
            activeDestinationAvailable = true,
            activeDestinationMarkedMissing = false,
        )
        assertEquals("backed_up_offline", status)
    }

    @Test fun distinguishesMissingOnAvailableDestinationFromNotBackedUp() {
        val status = BackupStatusRollup.resolve(
            replicas = emptyList(),
            locationAvailability = mapOf("locX" to true),
            previousStatus = "backed_up",
            hasRemoteId = true,
            signatureChanged = false,
            activeDestinationAvailable = true,
            activeDestinationMarkedMissing = true,
        )
        assertEquals("missing_on_destination", status)
    }

    @Test fun preservesOfflineBackedUpWhenLocalSignatureIsUnchanged() {
        val replicas = listOf(
            RemoteReplica("srv", "locX", "r1", "a1", "f1", sha, 100, "verified", 10, 10),
        )
        val status = BackupStatusRollup.resolve(
            replicas = replicas,
            locationAvailability = mapOf("locX" to false),
            previousStatus = "backed_up_offline",
            hasRemoteId = true,
            signatureChanged = true,
            activeDestinationAvailable = false,
            activeDestinationMarkedMissing = false,
        )
        assertEquals("modified", status)
    }

    @Test fun formatsNullOfflineCapacityWithoutShowingZeroBytes() {
        val formatted = BackupStatusRollup.formatCapacity(null, null, available = false) { "$it B" }
        assertEquals("Last seen capacity unavailable", formatted)
        val lastSeen = BackupStatusRollup.formatCapacity(500L, 1000L, available = false) { "$it B" }
        assertEquals("Last seen: 500 B available of 1000 B", lastSeen)
    }

    @Test fun parsesStorageLocationMetadataAndNullsSafely() {
        val json = JSONObject()
            .put("id", "11111111-1111-4111-8111-111111111111")
            .put("name", "My Passport")
            .put("kind", "removable_disk")
            .put("volumeLabel", "Passport")
            .put("lastMountPath", "X:\\")
            .put("filesystem", "NTFS")
            .put("available", false)
            .put("health", "disconnected")
            .put("isSelected", true)
            .put("capacityBytes", JSONObject.NULL)
            .put("freeBytes", JSONObject.NULL)
        val loc = StorageLocation.fromLocationJson("srv", json)
        assertEquals("X: (Passport)", loc.friendlyMount())
        assertEquals("Drive disconnected", loc.healthLabel())
        assertNull(loc.capacityBytes)
        assertNull(loc.freeBytes)
        assertTrue(loc.isSelected)
    }
}
