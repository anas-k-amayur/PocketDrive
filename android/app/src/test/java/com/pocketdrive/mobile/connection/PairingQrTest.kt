package com.pocketdrive.mobile.connection

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class PairingQrTest {
    @Test fun readsCandidateAddressesAndRemovesDuplicates() {
        val qr = PairingQr.parse(payload().toString(), now = 1000)
        assertEquals(listOf("https://192.168.44.2:47821/", "https://10.0.0.3:47821/"), qr.endpoints)
        assertEquals("Android Backup PC", qr.name)
        assertEquals(1200L, qr.expiresAt)
        assertEquals(false, qr.recovery)
    }

    @Test fun recoveryRequiresExplicitModeAndStillValidatesPinAndExpiry() {
        val recovery = payload().put("pairingMode","recover")
        val parsed = PairingQr.parse(recovery.toString(),now=1000)
        assertEquals(true, parsed.recovery)
        assertEquals(PairingQr.parse(payload().toString(),now=1000).endpoints,parsed.endpoints)
        assertThrows(IllegalArgumentException::class.java) { PairingQr.parse(recovery.toString(),now=1200) }
        assertThrows(IllegalArgumentException::class.java) {
            PairingQr.parse(recovery.put("certificateFingerprint","invalid").toString(),now=1000)
        }
        for (mode in listOf("",false,"Recover","renew",JSONObject.NULL)) {
            assertThrows(IllegalArgumentException::class.java) {
                PairingQr.parse(payload().put("pairingMode",mode).toString(),now=1000)
            }
        }
    }

    @Test fun rejectsExpiredOrUnsupportedCodes() {
        assertThrows(IllegalArgumentException::class.java) { PairingQr.parse(payload().toString(), now = 1200) }
        assertThrows(IllegalArgumentException::class.java) {
            PairingQr.parse(payload().put("protocolVersion", 2).toString(), now = 1000)
        }
    }

    @Test fun rejectsNonlocalOrAmbiguousAddressesAndBadPins() {
        for (host in listOf("127.0.0.1", "8.8.8.8", "server.local", "192.168.01.2", "192.168.1.1/path")) {
            assertThrows(IllegalArgumentException::class.java) {
                PairingQr.parse(payload().put("endpoints", JSONArray(listOf(host))).toString(), now = 1000)
            }
        }
        assertThrows(IllegalArgumentException::class.java) {
            PairingQr.parse(payload().put("certificateFingerprint", "invalid").toString(), now = 1000)
        }
    }

    private fun payload() = JSONObject()
        .put("protocolVersion", 1)
        .put("serverId", "55555555-5555-4555-8555-555555555555")
        .put("serverName", "Android Backup PC")
        .put("endpoints", JSONArray(listOf("192.168.44.2", "10.0.0.3", "192.168.44.2")))
        .put("port", 47821)
        .put("pairingToken", "ab".repeat(12))
        .put("certificateFingerprint", "cd".repeat(32))
        .put("expiresAt", 1200)
}
