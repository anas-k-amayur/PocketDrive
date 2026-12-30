package com.pocketdrive.mobile.connection

import org.json.JSONObject
import java.time.Instant
import java.util.UUID

data class PairingQr(
    val serverId: String,
    val name: String,
    val endpoints: List<String>,
    val token: String,
    val expiresAt: Long,
    val fingerprint: String,
    val recovery: Boolean = false,
) {
    companion object {
        fun parse(text: String, now: Long = Instant.now().epochSecond): PairingQr {
            require(text.length <= 4096) { "This QR code is too large." }
            val data = JSONObject(text)
            require(data.getInt("protocolVersion") == 1) { "This PocketDrive QR version is unsupported." }
            // Never treat an unknown mode as consent to replace an existing credential.
            val recovery = data.has("pairingMode")
            require(!recovery || data.opt("pairingMode") == "recover") { "Unsupported PocketDrive pairing mode." }
            val id = data.getString("serverId")
            require(UUID.fromString(id).toString() == id.lowercase()) { "Invalid PocketDrive server ID." }
            val name = data.getString("serverName")
            require(name.isNotBlank() && name.length <= 120 && name.none(Char::isISOControl))
            val token = data.getString("pairingToken")
            require(token.matches(Regex("[0-9a-f]{24}"))) { "Invalid PocketDrive pairing token." }
            val fingerprint = data.getString("certificateFingerprint")
            require(fingerprint.matches(Regex("[0-9a-f]{64}"))) { "Invalid certificate fingerprint." }
            val expiry = data.getLong("expiresAt")
            require(expiry > now) { "This QR code expired. Generate a new code on Windows." }
            val port = data.getInt("port")
            require(port in 1..65535) { "Invalid PocketDrive port." }
            val array = data.getJSONArray("endpoints")
            require(array.length() in 1..24) { "The QR code has no usable local network address." }
            val endpoints = List(array.length()) { index ->
                val host = array.getString(index)
                require(isLocal(host)) { "The QR code contains an invalid local network address." }
                "https://$host:$port/"
            }.distinct()
            return PairingQr(id, name, endpoints, token, expiry, fingerprint, recovery)
        }

        private fun isLocal(host: String): Boolean {
            val parts = host.split('.')
            if (parts.size != 4) return false
            val octets = parts.map { it.toIntOrNull()?.takeIf { value -> value in 0..255 && value.toString() == it } }
            if (octets.any { it == null }) return false
            return octets[0] == 10 || octets[0] == 172 && octets[1] in 16..31 ||
                octets[0] == 192 && octets[1] == 168 || octets[0] == 169 && octets[1] == 254
        }
    }
}
