package com.pocketdrive.mobile.connectivity

import android.annotation.SuppressLint
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiNetworkSpecifier
import android.net.wifi.WpsInfo
import android.net.wifi.p2p.WifiP2pConfig
import android.net.wifi.p2p.WifiP2pDevice
import android.net.wifi.p2p.WifiP2pManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import java.net.Inet4Address
import java.net.InetAddress

@SuppressLint("MissingPermission")
class WirelessConnections(
    private val context: Context,
    private val status: (String) -> Unit,
    private val peers: (List<WifiP2pDevice>) -> Unit,
    private val onLink: (WirelessLink?) -> Unit,
) {
    private val main = Handler(Looper.getMainLooper())
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private val direct = context.getSystemService(WifiP2pManager::class.java)
    private var channel: WifiP2pManager.Channel? = null
    private var requestedDirect = false
    private var linkedDirect = false
    private var accessPoint: ConnectivityManager.NetworkCallback? = null
    private var accessPointNetwork: Network? = null

    private val broadcasts = object : BroadcastReceiver() {
        override fun onReceive(context: Context, intent: Intent) {
            val current = channel ?: return
            when (intent.action) {
                WifiP2pManager.WIFI_P2P_PEERS_CHANGED_ACTION -> direct?.requestPeers(current) {
                    peers(it.deviceList.sortedBy { peer -> peer.deviceName })
                }
                WifiP2pManager.WIFI_P2P_CONNECTION_CHANGED_ACTION -> if (requestedDirect) inspectGroup(current)
                WifiP2pManager.WIFI_P2P_STATE_CHANGED_ACTION -> {
                    val state = intent.getIntExtra(WifiP2pManager.EXTRA_WIFI_STATE, -1)
                    if (state == WifiP2pManager.WIFI_P2P_STATE_DISABLED) {
                        if (requestedDirect) abandonDirect()
                        peers(emptyList())
                        status("Wi-Fi Direct is disabled. Turn on Wi-Fi and check the device's location settings.")
                    }
                }
            }
        }
    }

    private fun directChannel(): WifiP2pManager.Channel? {
        channel?.let { return it }
        val manager = direct ?: return null
        val initial = manager.initialize(context, main.looper) {
            releaseChannel()
            status("Android closed the Wi-Fi Direct channel. Start discovery again.")
        } ?: return null
        val actions = IntentFilter().apply {
            addAction(WifiP2pManager.WIFI_P2P_PEERS_CHANGED_ACTION)
            addAction(WifiP2pManager.WIFI_P2P_CONNECTION_CHANGED_ACTION)
            addAction(WifiP2pManager.WIFI_P2P_STATE_CHANGED_ACTION)
        }
        if (Build.VERSION.SDK_INT >= 33) context.registerReceiver(broadcasts, actions, Context.RECEIVER_EXPORTED)
        else context.registerReceiver(broadcasts, actions)
        channel = initial
        return initial
    }

    fun discoverDirect() {
        check(!requestedDirect) { "Disconnect the current Wi-Fi Direct group before searching again." }
        releaseAccessPoint()
        val current = directChannel()
        if (current == null) {
            status("Wi-Fi Direct is unavailable on this phone.")
            return
        }
        status("Searching for nearby Wi-Fi Direct peers…")
        direct?.discoverPeers(current, action("Wi-Fi Direct discovery") {
            direct.requestPeers(current) { peers(it.deviceList.sortedBy { peer -> peer.deviceName }) }
        })
    }

    @Suppress("DEPRECATION")
    fun connectDirect(peer: WifiP2pDevice) {
        check(!requestedDirect) { "Disconnect the current Wi-Fi Direct group before choosing a peer." }
        val current = directChannel() ?: error("Wi-Fi Direct is unavailable.")
        releaseAccessPoint()
        val config = WifiP2pConfig().apply {
            deviceAddress = peer.deviceAddress
            wps = WpsInfo().apply { setup = WpsInfo.PBC }
            groupOwnerIntent = 0
        }
        requestedDirect = true
        status("Establishing Wi-Fi Direct. Accept the Windows and Android prompts if shown.")
        direct?.connect(current, config, action("Wi-Fi Direct connection", failure = { abandonDirect() }) {
            inspectGroup(current)
        })
    }

    private fun inspectGroup(current: WifiP2pManager.Channel) {
        direct?.requestConnectionInfo(current) { info ->
            if (!requestedDirect || channel != current) return@requestConnectionInfo
            if (!info.groupFormed) {
                if (linkedDirect) {
                    abandonDirect()
                    status("The Wi-Fi Direct group disconnected.")
                }
                return@requestConnectionInfo
            }
            linkedDirect = true
            if (info.isGroupOwner) {
                onLink(WirelessLink("Wi-Fi Direct", null, null))
                status("Wi-Fi Direct is connected and Android owns the group. Use the Windows peer IP shown by PocketDrive.")
            } else {
                onLink(WirelessLink("Wi-Fi Direct", info.groupOwnerAddress, null))
                status("Wi-Fi Direct group formed. Use the certificate shown on Windows to verify the server.")
            }
        }
    }

    fun joinAccessPoint(ssid: String, passphrase: String) {
        require(ssid.isNotBlank() && passphrase.length in 8..63) { "Enter the Windows SSID and WPA2 passphrase." }
        check(!requestedDirect) { "Disconnect Wi-Fi Direct before requesting a private access point." }
        releaseAccessPoint()
        val manager = connectivity ?: error("Android network control is unavailable.")
        val specifier = WifiNetworkSpecifier.Builder().setSsid(ssid).setWpa2Passphrase(passphrase).build()
        val request = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
            .setNetworkSpecifier(specifier).build()
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) = onMain {
                accessPointNetwork = network
                onLink(WirelessLink("Private access point", null, network))
                status("Private Wi-Fi joined. Resolving the Windows address…")
            }

            override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) = onMain {
                if (network == accessPointNetwork) {
                    val gateway = properties.routes.firstOrNull { it.isDefaultRoute && it.gateway is Inet4Address }?.gateway
                    onLink(WirelessLink("Private access point", gateway, network))
                    status(if (gateway == null) "Private Wi-Fi joined. Enter the private Wi-Fi address shown on Windows."
                    else "Private Wi-Fi joined. Verify the Windows certificate before testing.")
                }
            }

            override fun onUnavailable() = onMain {
                accessPoint = null
                accessPointNetwork = null
                onLink(null)
                status("The private network request was denied, unavailable, or timed out.")
            }

            override fun onLost(network: Network) = onMain {
                if (network == accessPointNetwork) {
                    accessPointNetwork = null
                    onLink(null)
                    status("Private Wi-Fi disconnected. Rejoin it to resume the transfer.")
                }
            }

            private fun onMain(action: () -> Unit) {
                main.post { if (accessPoint === this) action() }
            }
        }
        accessPoint = callback
        try {
            manager.requestNetwork(request, callback, 45_000)
        } catch (error: RuntimeException) {
            accessPoint = null
            throw error
        }
        status("Approve the Android request to join the private Wi-Fi network.")
    }

    fun disconnect() {
        releaseAccessPoint()
        val current = channel
        if (requestedDirect && current != null) {
            if (linkedDirect) direct?.removeGroup(current, action("Removing the Wi-Fi Direct group"))
            else direct?.cancelConnect(current, action("Canceling the Wi-Fi Direct request"))
        }
        abandonDirect()
        onLink(null)
        status("Disconnected from the selected private link.")
    }

    fun defaultNetworkSummary(): String {
        val manager = connectivity ?: return "Android default network is unavailable."
        val caps = manager.activeNetwork?.let(manager::getNetworkCapabilities) ?: return "Android default network is unavailable."
        val transport = when {
            caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN) -> "VPN"
            caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> "cellular"
            caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> "Wi-Fi"
            caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> "Ethernet"
            else -> "another transport"
        }
        val validated = caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED)
        return "Android default network is $transport. Android internet validation is ${if (validated) "present" else "absent"}."
    }

    fun close() {
        disconnect()
        releaseChannel()
    }

    private fun releaseAccessPoint() {
        val request = accessPoint ?: return
        accessPoint = null
        accessPointNetwork = null
        runCatching { connectivity?.unregisterNetworkCallback(request) }
        onLink(null)
    }

    private fun abandonDirect() {
        val wasRequested = requestedDirect
        requestedDirect = false
        linkedDirect = false
        if (wasRequested) onLink(null)
    }

    private fun releaseChannel() {
        val current = channel ?: return
        channel = null
        abandonDirect()
        context.unregisterReceiver(broadcasts)
        current.close()
    }

    private fun action(
        label: String,
        failure: () -> Unit = {},
        success: () -> Unit = {},
    ) = object : WifiP2pManager.ActionListener {
        override fun onSuccess() = success()

        override fun onFailure(reason: Int) {
            failure()
            val message = when (reason) {
                WifiP2pManager.BUSY -> "Android Wi-Fi Direct is busy. Disconnect existing groups and try again."
                WifiP2pManager.P2P_UNSUPPORTED -> "Wi-Fi Direct is unsupported."
                else -> "Android returned Wi-Fi Direct error $reason. Check that Wi-Fi and location are enabled."
            }
            status("$label failed. $message")
        }
    }
}

data class WirelessLink(val method: String, val host: InetAddress?, val network: Network?)
