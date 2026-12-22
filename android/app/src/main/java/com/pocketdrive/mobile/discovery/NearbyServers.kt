package com.pocketdrive.mobile.discovery

import android.annotation.SuppressLint
import android.bluetooth.BluetoothManager
import android.bluetooth.le.BluetoothLeScanner
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanFilter
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.Context
import android.net.Network
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.ext.SdkExtensions
import java.net.Inet4Address
import java.net.InetAddress

data class DiscoveredServer(val name: String, val host: InetAddress, val port: Int, val network: Network?)

@SuppressLint("MissingPermission")
@Suppress("DEPRECATION")
class NearbyServers(
    private val context: Context,
    private val status: (String) -> Unit,
    private val localServers: (List<DiscoveredServer>) -> Unit,
    private val bluetoothServers: (List<String>) -> Unit,
) {
    private val main = Handler(Looper.getMainLooper())
    private val nsd = context.getSystemService(NsdManager::class.java)
    private val multicast = context.applicationContext.getSystemService(WifiManager::class.java)
    private var wifiLock: WifiManager.MulticastLock? = null
    private var nsdListener: NsdManager.DiscoveryListener? = null
    private val pending = ArrayDeque<NsdServiceInfo>()
    private val resolving = mutableSetOf<String>()
    private val found = mutableMapOf<String, DiscoveredServer>()
    private val visibleNames = mutableSetOf<String>()
    private var scanner: BluetoothLeScanner? = null
    private var scan: ScanCallback? = null
    private val bleIds = mutableSetOf<String>()

    fun discoverLocal() {
        stopLocal()
        found.clear()
        localServers(emptyList())
        val manager = nsd ?: error("Local discovery is unavailable on this phone.")
        if (Build.VERSION.SDK_INT < 33 || SdkExtensions.getExtensionVersion(Build.VERSION_CODES.TIRAMISU) < 7) {
            wifiLock = multicast?.createMulticastLock("PocketDrive-discovery")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        }
        val listener = object : NsdManager.DiscoveryListener {
            override fun onDiscoveryStarted(serviceType: String) = applyCurrent {
                status("Searching for PocketDrive servers on local networks…")
            }

            override fun onServiceFound(info: NsdServiceInfo) = applyCurrent {
                val name = info.serviceName
                if (visibleNames.size < 32 && visibleNames.add(name)) pending.addLast(info)
                resolveNext(manager, this)
            }

            override fun onServiceLost(info: NsdServiceInfo) = applyCurrent {
                val name = info.serviceName
                visibleNames.remove(name)
                found.remove(name)
                pending.removeAll { it.serviceName == name }
                publishLocal()
            }

            override fun onDiscoveryStopped(serviceType: String) = applyCurrent { releaseLocal() }

            override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) = applyCurrent {
                releaseLocal()
                status("Local discovery could not start (Android error $errorCode). Enter the Windows address manually.")
            }

            override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) = Unit

            private fun applyCurrent(action: () -> Unit) {
                main.post { if (nsdListener === this) action() }
            }
        }
        nsdListener = listener
        try {
            manager.discoverServices(SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
        } catch (error: RuntimeException) {
            releaseLocal()
            throw error
        }
        main.postDelayed({
            if (nsdListener === listener) {
                if (found.isEmpty()) status("No PocketDrive server responded to local discovery. Enter the Windows address manually.")
                stopLocal()
            }
        }, 20_000)
    }

    private fun resolveNext(manager: NsdManager, listener: NsdManager.DiscoveryListener) {
        if (resolving.isNotEmpty() || pending.isEmpty()) return
        val info = pending.removeFirst()
        val name = info.serviceName
        resolving.add(name)
        manager.resolveService(info, object : NsdManager.ResolveListener {
            override fun onResolveFailed(serviceInfo: NsdServiceInfo, errorCode: Int) = finish(null)

            override fun onServiceResolved(serviceInfo: NsdServiceInfo) = finish(serviceInfo)

            private fun finish(result: NsdServiceInfo?) {
                main.post {
                    if (nsdListener !== listener) return@post
                    resolving.remove(name)
                    if (result != null && visibleNames.contains(name)) addResolved(name, result)
                    resolveNext(manager, listener)
                }
            }
        })
    }

    private fun addResolved(name: String, result: NsdServiceInfo) {
        val addresses = if (Build.VERSION.SDK_INT >= 34) result.hostAddresses else listOfNotNull(result.host)
        val host = addresses.firstOrNull { it is Inet4Address && !it.isLoopbackAddress }
            ?: addresses.firstOrNull { !it.isLinkLocalAddress && !it.isLoopbackAddress } ?: return
        val network = if (Build.VERSION.SDK_INT >= 33) result.network else null
        if (result.port in 1..65535) {
            found[name] = DiscoveredServer(name, host, result.port, network)
            publishLocal()
            status("PocketDrive server discovered. Select it and confirm its Windows certificate SHA-256.")
        }
    }

    private fun publishLocal() = localServers(found.values.sortedBy { it.name })

    fun discoverBluetooth() {
        stopBluetooth()
        bleIds.clear()
        bluetoothServers(emptyList())
        val manager = context.getSystemService(BluetoothManager::class.java)
        val adapter = manager?.adapter ?: error("Bluetooth is unavailable on this phone.")
        check(adapter.isEnabled) { "Turn on Bluetooth to look for nearby PocketDrive devices." }
        val available = adapter.bluetoothLeScanner ?: error("Bluetooth LE scanning is unavailable.")
        val callback = object : ScanCallback() {
            override fun onScanResult(callbackType: Int, result: ScanResult) {
                val data = result.scanRecord?.getManufacturerSpecificData(EXPERIMENTAL_COMPANY_ID) ?: return
                if (data.size != BLE_PREFIX.size + 8 || !data.copyOfRange(0, BLE_PREFIX.size).contentEquals(BLE_PREFIX)) return
                val id = data.copyOfRange(BLE_PREFIX.size, data.size).toString(Charsets.US_ASCII)
                if (!id.matches(Regex("[0-9a-f]{8}"))) return
                main.post {
                    if (scan === this && bleIds.size < 32 && bleIds.add(id)) {
                        bluetoothServers(bleIds.sorted())
                        status("PocketDrive Bluetooth signal found. Choose a Wi-Fi connection to continue.")
                    }
                }
            }

            override fun onScanFailed(errorCode: Int) {
                main.post {
                    if (scan === this) {
                        stopBluetooth()
                        status("Bluetooth discovery failed (Android error $errorCode). Wi-Fi tests are still available.")
                    }
                }
            }
        }
        val filter = ScanFilter.Builder().setManufacturerData(EXPERIMENTAL_COMPANY_ID, BLE_PREFIX).build()
        val settings = ScanSettings.Builder().setScanMode(ScanSettings.SCAN_MODE_LOW_POWER).build()
        available.startScan(listOf(filter), settings, callback)
        scanner = available
        scan = callback
        status("Searching for nearby PocketDrive Bluetooth signals…")
        main.postDelayed({
            if (scan === callback) {
                stopBluetooth()
                if (bleIds.isEmpty()) status("No PocketDrive Bluetooth signal found.")
            }
        }, 12_000)
    }

    fun close() {
        stopLocal()
        stopBluetooth()
        main.removeCallbacksAndMessages(null)
    }

    private fun stopLocal() {
        val listener = nsdListener ?: return
        releaseLocal()
        runCatching { nsd?.stopServiceDiscovery(listener) }
    }

    private fun releaseLocal() {
        nsdListener = null
        pending.clear()
        resolving.clear()
        visibleNames.clear()
        wifiLock?.release()
        wifiLock = null
    }

    private fun stopBluetooth() {
        val callback = scan ?: return
        scan = null
        runCatching { scanner?.stopScan(callback) }
        scanner = null
    }

    companion object {
        private const val SERVICE_TYPE = "_pocketdrive._tcp."
        private const val EXPERIMENTAL_COMPANY_ID = 0xfffe
        private val BLE_PREFIX = "PocketDrive".toByteArray(Charsets.US_ASCII) + byteArrayOf(1)
    }
}
