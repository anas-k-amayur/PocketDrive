package com.pocketdrive.mobile.connection

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Build
import com.pocketdrive.mobile.security.TrustedServer
import com.pocketdrive.mobile.security.TrustedServers
import com.pocketdrive.mobile.transport.ApiFailure
import com.pocketdrive.mobile.transport.PocketDriveApi
import com.pocketdrive.mobile.transport.parseEndpoint
import org.json.JSONObject
import java.io.IOException
import java.util.concurrent.ExecutorCompletionService
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLException

data class ConnectedServer(val trusted: TrustedServer, val network: Network?, val storage: JSONObject) {
    fun open() = PocketDriveApi(parseEndpoint(trusted.address), trusted.fingerprint, network, trusted.token)
}

class ServerConnection(context: Context) {
    private val trusted = TrustedServers(context)
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)

    fun last() = trusted.last()

    /**
     * Checks whether a local Wi-Fi, Ethernet, or hotspot private IPv4 interface is currently active.
     * Deliberately does not require NET_CAPABILITY_INTERNET so router-free hotspots are treated as available.
     */
    fun isLocalNetworkAvailable(): Boolean {
        val hasLocalTransport = connectivity.allNetworks.any { network ->
            val capabilities = connectivity.getNetworkCapabilities(network)
            capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true ||
                capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true
        }
        if (hasLocalTransport) return true
        return runCatching {
            val interfaces = java.net.NetworkInterface.getNetworkInterfaces() ?: return@runCatching false
            while (interfaces.hasMoreElements()) {
                val iface = interfaces.nextElement()
                if (!iface.isUp || iface.isLoopback) continue
                val addrs = iface.inetAddresses
                while (addrs.hasMoreElements()) {
                    val addr = addrs.nextElement()
                    if (addr is java.net.Inet4Address && !addr.isLoopbackAddress && addr.isSiteLocalAddress) {
                        return@runCatching true
                    }
                }
            }
            false
        }.getOrDefault(false)
    }

    fun connect(qr: PairingQr? = null): ConnectedServer {
        require(qr?.recovery != true) { "Confirm recovery on the phone first." }
        val saved = if (qr == null) trusted.last() else trusted.load(qr.fingerprint)
        val fingerprint = qr?.fingerprint ?: saved?.fingerprint
            ?: throw IOException("Scan the QR code displayed on Windows.")
        val endpoints = qr?.endpoints ?: checkNotNull(saved).endpoints
        val expectedId = qr?.serverId ?: saved?.id.orEmpty()
        val route = probe(endpoints, fingerprint, expectedId)
        val record = if (saved == null) pair(qr, route, fingerprint, endpoints) else
            saved.copy(address = route.address, endpoints = (listOf(route.address) + endpoints).distinct(),
                id = route.id, name = route.name)
        if (record != saved) synchronized(pairingLock) {
            // A slow background probe must not restore an older token after confirmed recovery.
            if (saved == null || trusted.load(fingerprint) == saved) trusted.save(record)
        }
        val session = try {
            authenticate(record, route.network)
        } catch (error: ApiFailure) {
            if (error.status != 401 || qr == null || saved == null) throw error
            val renewed = pair(qr, route, fingerprint, endpoints)
            trusted.save(renewed)
            authenticate(renewed, route.network)
        }
        return session
    }

    /** Only the explicit recovery confirmation may consume this one-use QR. Deliberately
     * bypass stored credentials, including a still-valid token or a lost Android Keystore key. */
    fun recoverConfirmed(qr: PairingQr, rotated: (sameDevice: Boolean) -> Unit): ConnectedServer {
        require(qr.recovery)
        val route = probe(qr.endpoints,qr.fingerprint,qr.serverId)
        require(qr.expiresAt > java.time.Instant.now().epochSecond) { "This QR code expired. Generate a new code on Windows." }
        val record = pair(qr,route,qr.fingerprint,qr.endpoints)
        // Windows has now invalidated the previous token. Preserve the replacement even
        // if the local network drops between the pairing response and the storage query.
        val sameDevice = synchronized(pairingLock) {
            val previous = runCatching { trusted.load(qr.fingerprint) }.getOrNull()
            trusted.save(record)
            previous != null && previous.id == record.id && previous.deviceId.isNotBlank() &&
                previous.deviceId == record.deviceId
        }
        rotated(sameDevice)
        return authenticate(record,route.network)
    }

    private companion object { val pairingLock = Any() }

    private fun pair(qr: PairingQr?, route: Route, fingerprint: String, endpoints: List<String>): TrustedServer {
        checkNotNull(qr)
        val result = PocketDriveApi(parseEndpoint(route.address), fingerprint, route.network, null).use {
            it.pair(qr.token, Build.MODEL.filterNot(Char::isISOControl).take(80).ifBlank { "Android" })
        }
        return TrustedServer(fingerprint, route.address, result.token, route.id, route.name,
            (listOf(route.address) + endpoints).distinct(), result.deviceId)
    }

    private fun authenticate(record: TrustedServer, network: Network?): ConnectedServer =
        PocketDriveApi(parseEndpoint(record.address), record.fingerprint, network, record.token).use {
            ConnectedServer(record, network, it.storage())
        }

    private fun probe(endpoints: List<String>, fingerprint: String, expectedId: String): Route {
        val networks = connectivity.allNetworks.filter { network ->
            val capabilities = connectivity.getNetworkCapabilities(network)
            capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true ||
                capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) == true
        }
        val candidates = endpoints.flatMap { address ->
            (listOf<Network?>(null) + networks.take(4)).map { address to it }
        }.distinct()
        val pool = Executors.newFixedThreadPool(minOf(8, candidates.size))
        val probes = ExecutorCompletionService<Route>(pool)
        var identityFailure = false
        try {
            candidates.forEach { (address, network) ->
                probes.submit {
                    PocketDriveApi(parseEndpoint(address), fingerprint, network, null, connectTimeoutSeconds = 4).use { api ->
                        val info = api.serverInfo()
                        val id = info.getString("serverId")
                        if ((expectedId.isNotEmpty() && id != expectedId) || info.optInt("protocolVersion") != 1) {
                            throw SSLException("Windows server identity or protocol changed.")
                        }
                        Route(address, network, id, info.getString("name"))
                    }
                }
            }
            val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(12)
            repeat(candidates.size) {
                val result = probes.poll(maxOf(0L, deadline - System.nanoTime()), TimeUnit.NANOSECONDS)
                    ?: return@repeat
                try {
                    return result.get()
                } catch (error: java.util.concurrent.ExecutionException) {
                    identityFailure = identityFailure || error.cause is SSLException
                }
            }
        } finally {
            pool.shutdownNow()
        }
        if (identityFailure) throw IOException("Windows server identity could not be verified. Scan its current QR code.")
        throw IOException("Windows is unreachable. Join the same Wi-Fi network or hotspot and try again.")
    }

    private data class Route(val address: String, val network: Network?, val id: String, val name: String)
}
