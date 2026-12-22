package com.pocketdrive.mobile

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Network
import android.net.Uri
import android.net.wifi.p2p.WifiP2pDevice
import android.os.Build
import android.os.Bundle
import android.text.InputType
import android.view.View
import android.view.WindowInsets
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import com.pocketdrive.mobile.connectivity.WirelessConnections
import com.pocketdrive.mobile.connectivity.WirelessLink
import com.pocketdrive.mobile.discovery.DiscoveredServer
import com.pocketdrive.mobile.discovery.NearbyServers
import com.pocketdrive.mobile.security.TrustedServer
import com.pocketdrive.mobile.security.TrustedServers
import com.pocketdrive.mobile.transfer.TestTransfers
import com.pocketdrive.mobile.transport.DEFAULT_PORT
import com.pocketdrive.mobile.transport.PocketDriveApi
import com.pocketdrive.mobile.transport.normalizeFingerprint
import com.pocketdrive.mobile.transport.parseEndpoint
import com.pocketdrive.mobile.transport.validateTransferId
import okhttp3.HttpUrl
import java.io.File
import java.net.Inet6Address
import java.net.InetAddress
import java.util.concurrent.Executors
import javax.net.ssl.SSLException

@Suppress("DEPRECATION")
class MainActivity : Activity() {
    private lateinit var content: LinearLayout
    private lateinit var status: TextView
    private lateinit var operation: TextView
    private lateinit var route: TextView
    private lateinit var directPeers: LinearLayout
    private lateinit var localServers: LinearLayout
    private lateinit var bleServers: TextView
    private lateinit var address: EditText
    private lateinit var fingerprint: EditText
    private lateinit var pairingCode: EditText
    private lateinit var message: EditText
    private lateinit var transferId: EditText
    private lateinit var source: TextView
    private lateinit var saveDownload: Button
    private lateinit var wireless: WirelessConnections
    private lateinit var discovery: NearbyServers
    private lateinit var trusted: TrustedServers
    private lateinit var transfers: TestTransfers

    private val worker = Executors.newSingleThreadExecutor()
    private val testButtons = mutableListOf<Button>()
    private var busy = false
    private var pendingPermissionAction: (() -> Unit)? = null
    private var privateLink: WirelessLink? = null
    private var localNetwork: Network? = null
    private var pendingSourceFingerprint: String? = null
    private var verifiedFile: File? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        trusted = TrustedServers(applicationContext)
        transfers = TestTransfers(applicationContext)
        pendingSourceFingerprint = savedInstanceState?.getString("pendingSourceFingerprint")
        verifiedFile = savedInstanceState?.getString("verifiedFile")?.let(::File)?.takeIf { it.isFile }
        wireless = WirelessConnections(this, ::setWirelessStatus, ::showPeers, ::selectPrivateLink)
        discovery = NearbyServers(this, ::setWirelessStatus, ::showLocalServers) { ids ->
            bleServers.text = ids.joinToString("\n") { "PocketDrive $it" }
        }
        buildScreen()
        if (savedInstanceState == null) restoreTrustedServer() else {
            address.setText(savedInstanceState.getString("address"))
            fingerprint.setText(savedInstanceState.getString("fingerprint"))
            transferId.setText(savedInstanceState.getString("transferId"))
            showSource()
        }
    }

    private fun buildScreen() {
        val screen = ScrollView(this).apply { isFillViewport = true }
        content = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        screen.addView(content)
        screen.setOnApplyWindowInsetsListener { _, insets ->
            if (Build.VERSION.SDK_INT >= 30) {
                val safe = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout())
                content.setPadding(dp(20) + safe.left, dp(16) + safe.top, dp(20) + safe.right, dp(24) + safe.bottom)
            } else {
                content.setPadding(dp(20), dp(16), dp(20), dp(24))
            }
            insets
        }
        setContentView(screen)

        heading("PocketDrive", 30f)
        label("Wireless connectivity test")
        status = label("Choose a wireless discovery method or enter the Windows address.").apply {
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        }
        route = label("Connection method · Manual address")

        heading("Wireless connection")
        button("Find Wi-Fi Direct peers") { withPermissions(wifiPermissions()) { wireless.discoverDirect() } }
        directPeers = column()
        button("Join private access point") { showAccessPointDialog() }
        button("Find local network servers") { discovery.discoverLocal() }
        localServers = column()
        button("Find nearby Bluetooth devices") { withPermissions(blePermissions()) { discovery.discoverBluetooth() } }
        bleServers = label("")
        button("Disconnect wireless link") {
            localNetwork = null
            wireless.disconnect()
        }
        button("Check Android default network") { setWirelessStatus(wireless.defaultNetworkSummary()) }

        heading("Server and pairing")
        address = field("Server address", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI)
        fingerprint = field("Certificate SHA-256", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS)
        pairingCode = field("Pairing code", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD)
        testButton("Pair") { pair() }
        testButton("Check connection") { checkConnection() }
        testButton("Forget pairing on this phone") {
            val pin = normalizeFingerprint(fingerprint.value())
            runTask("Removing saved pairing…") {
                trusted.forget(pin)
                onUi { setOperation("Pairing removed from Android.") }
            }
        }
        heading("Message and file tests")
        operation = label("Pair with Windows to run authenticated tests.").apply {
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            setTextIsSelectable(true)
        }
        message = field("Test message").apply { setText("Hello from PocketDrive Mobile") }
        testButton("Send test message") { echo() }
        testButton("Choose test file") { chooseSource() }
        source = label("No test file selected.")
        testButton("Upload / resume") { upload() }
        transferId = field("Transfer ID", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS)
        testButton("Download transfer") { download() }
        saveDownload = testButton("Save verified download") { chooseExport() }.apply { isEnabled = verifiedFile != null }
    }

    private fun restoreTrustedServer() {
        runTask("Checking for a saved pairing…") {
            val record = trusted.last()
            if (record == null) {
                onUi { setOperation("Pair with Windows to run authenticated tests.") }
                return@runTask
            }
            onUi {
                address.setText(record.address)
                fingerprint.setText(record.fingerprint)
                transferId.setText(transfers.lastTransferId(record.fingerprint).orEmpty())
                showSource()
                setOperation("Saved pairing found. Rejoin the private link if needed, then check the connection.")
            }
        }
    }

    private fun showAccessPointDialog() {
        withPermissions(wifiPermissions()) {
            val inputs = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                setPadding(dp(20), 0, dp(20), 0)
            }
            val ssid = field("Windows SSID", parent = inputs)
            val key = field("Windows Wi-Fi passphrase", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_PASSWORD, inputs)
            android.app.AlertDialog.Builder(this).setTitle("Join private access point")
                .setView(inputs).setNegativeButton("Cancel", null).setPositiveButton("Request connection") { _, _ ->
                    handle { wireless.joinAccessPoint(ssid.value(), key.text.toString()) }
                }.show()
        }
    }

    private fun showPeers(peers: List<WifiP2pDevice>) {
        directPeers.removeAllViews()
        for (peer in peers) {
            button(peer.deviceName.takeIf { it.isNotBlank() } ?: peer.deviceAddress, directPeers) {
                withPermissions(wifiPermissions()) { wireless.connectDirect(peer) }
            }
        }
        if (peers.isNotEmpty()) setWirelessStatus("Wi-Fi Direct peers found. Select the Windows computer.")
    }

    private fun showLocalServers(servers: List<DiscoveredServer>) {
        localServers.removeAllViews()
        for (server in servers) {
            val display = displayAddress(server.host, server.port)
            button("${server.name} · $display", localServers) {
                localNetwork = server.network
                address.setText(display)
                route.text = "Connection method · ${privateLink?.method ?: "Existing local network"}"
                setWirelessStatus("Server address selected. Enter its Windows certificate SHA-256 to continue.")
            }
        }
    }

    private fun selectPrivateLink(link: WirelessLink?) {
        privateLink = link
        localNetwork = null
        route.text = "Connection method · ${link?.method ?: "Manual address"}"
        link?.host?.let { host ->
            if (host is Inet6Address && host.isLinkLocalAddress) {
                setWirelessStatus("Android reported a scoped IPv6 address. Use the Windows IPv4 address if available.")
            } else {
                val port = runCatching { parseEndpoint(address.value()).port }.getOrDefault(DEFAULT_PORT)
                address.setText(displayAddress(host, port))
            }
        }
    }

    private fun displayAddress(host: InetAddress, port: Int): String {
        val hostAddress = requireNotNull(host.hostAddress) { "Android returned an empty Windows address." }
        return if (host is Inet6Address) "[${hostAddress.substringBefore('%')}]:$port" else "$hostAddress:$port"
    }

    private fun pair() {
        val connection = options()
        val code = pairingCode.value()
        require(code.matches(Regex("[0-9a-fA-F]{24}"))) { "Enter the 24-character pairing code shown on Windows." }
        val name = "Android ${Build.MODEL}".take(80)
        runTask("Authenticating the Windows certificate and pairing…") {
            connection.open().use { api ->
                val result = api.pair(code, name)
                trusted.save(TrustedServer(connection.fingerprint, connection.address.toString(), result.token))
                onUi {
                    pairingCode.text.clear()
                    showSource()
                    transferId.setText(transfers.lastTransferId(connection.fingerprint).orEmpty())
                    setOperation("Paired with Windows. Android device ID ${result.deviceId}.")
                }
            }
        }
    }

    private fun checkConnection() {
        val connection = options()
        runTask("Checking the pinned HTTPS connection…") {
            val token = trusted.load(connection.fingerprint)?.token
            connection.open(token).use { api ->
                check(api.health() == "ok") { "Windows returned an unexpected health status." }
                val detail = if (token == null) "Pair to send messages and files." else {
                    check(api.echo("PocketDrive connection check") == "PocketDrive connection check") {
                        "Windows returned an unexpected echo response."
                    }
                    "Trusted pairing authenticated."
                }
                if (token != null) trusted.save(TrustedServer(connection.fingerprint, connection.address.toString(), token))
                onUi { setOperation("Connected to Windows over pinned HTTPS. $detail") }
            }
        }
    }

    private fun echo() {
        val connection = options()
        val text = message.value()
        require(text.isNotEmpty() && text.length <= 256) { "Enter a test message up to 256 characters." }
        runTask("Sending the test message…") {
            val echoed = useTrusted(connection) { it.echo(text) }
            check(echoed == text) { "Windows echo did not match the test message." }
            onUi { setOperation("Windows replied: $echoed") }
        }
    }

    private fun chooseSource() {
        pendingSourceFingerprint = normalizeFingerprint(fingerprint.value())
        val picker = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE)
            type = "*/*"
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION)
        }
        startActivityForResult(picker, PICK_SOURCE)
    }

    private fun showSource() {
        val pin = runCatching { normalizeFingerprint(fingerprint.value()) }.getOrNull()
        val uri = pin?.let(transfers::selected)
        source.text = if (uri == null) "No test file selected." else "Test file selected through Android’s document picker."
    }

    private fun upload() {
        val connection = options()
        val file = transfers.selected(connection.fingerprint) ?: error("Choose a test file first.")
        runTask("Preparing the test upload…") {
            val result = useTrusted(connection) { api ->
                transfers.upload(api, connection.fingerprint, file) { onUi { setOperation(it) } }
            }
            onUi {
                transferId.setText(result.id)
                setOperation("Upload verified on Windows.\nTransfer ${result.id}\nSHA-256 ${result.sha256}")
            }
        }
    }

    private fun download() {
        val connection = options()
        val id = validateTransferId(transferId.value())
        runTask("Preparing the test download…") {
            val file = useTrusted(connection) { api ->
                transfers.download(api, id, connection.fingerprint) { onUi { setOperation(it) } }
            }
            onUi {
                verifiedFile = file
                setOperation("Download SHA-256 verified. Save it with the Android file picker.")
            }
        }
    }

    private fun chooseExport() {
        val file = verifiedFile ?: error("Download and verify a transfer first.")
        val picker = Intent(Intent.ACTION_CREATE_DOCUMENT).apply {
            addCategory(Intent.CATEGORY_OPENABLE)
            type = "application/octet-stream"
            putExtra(Intent.EXTRA_TITLE, "PocketDrive-${file.name.substringBefore('-')}.bin")
        }
        startActivityForResult(picker, SAVE_DOWNLOAD)
    }

    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        val uri = if (resultCode == RESULT_OK) data?.data else null
        when (requestCode) {
            PICK_SOURCE -> {
                val pin = pendingSourceFingerprint
                pendingSourceFingerprint = null
                if (uri == null || pin == null) return
                handle {
                    contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    val previous = transfers.selected(pin)
                    transfers.select(pin, uri)
                    if (previous != null && previous != uri && !transfers.isSelected(previous)) {
                        runCatching { contentResolver.releasePersistableUriPermission(previous, Intent.FLAG_GRANT_READ_URI_PERMISSION) }
                    }
                    showSource()
                    setOperation("Test file ready for upload.")
                }
            }
            SAVE_DOWNLOAD -> {
                val file = verifiedFile
                if (uri == null || file == null) return
                runTask("Saving the verified file…") {
                    transfers.export(file, uri)
                    onUi { setOperation("Verified download saved.") }
                }
            }
        }
    }

    private fun options() = ConnectionOptions(
        parseEndpoint(address.value()), normalizeFingerprint(fingerprint.value()), privateLink?.network ?: localNetwork,
    )

    private fun <T> useTrusted(options: ConnectionOptions, action: (PocketDriveApi) -> T): T {
        val token = trusted.load(options.fingerprint)?.token
            ?: error("Pair with Windows before using authenticated tests.")
        return options.open(token).use(action)
    }

    private fun runTask(initial: String, task: () -> Unit) {
        check(!busy) { "Wait for the current test to finish." }
        busy = true
        toggleTestButtons()
        setOperation(initial)
        worker.execute {
            try {
                task()
            } catch (error: Exception) {
                onUi { setOperation(errorMessage(error)) }
            } finally {
                onUi {
                    busy = false
                    toggleTestButtons()
                }
            }
        }
    }

    private fun toggleTestButtons() {
        testButtons.forEach { it.isEnabled = !busy }
        saveDownload.isEnabled = !busy && verifiedFile != null
    }

    private fun onUi(action: () -> Unit) = runOnUiThread { if (!isDestroyed && !isFinishing) action() }

    private fun handle(action: () -> Unit) {
        try {
            action()
        } catch (error: Exception) {
            setOperation(errorMessage(error))
        }
    }

    private fun errorMessage(error: Exception): String = when (error) {
        is SSLException -> "HTTPS verification failed. Compare the certificate SHA-256 with the Windows display."
        is java.net.SocketTimeoutException -> "The connection timed out. Check Wi-Fi, Windows Firewall, and the server address."
        is java.net.ConnectException -> "Windows is unreachable at that address. Check Wi-Fi, the server, and its port."
        is SecurityException -> "Android denied access. Check nearby-device permissions or choose the test file again."
        is org.json.JSONException -> "Windows returned a response the PocketDrive test client could not read."
        else -> error.localizedMessage ?: "PocketDrive could not complete this test."
    }

    private fun wifiPermissions(): Array<String> = if (Build.VERSION.SDK_INT >= 33) {
        arrayOf(Manifest.permission.NEARBY_WIFI_DEVICES)
    } else {
        arrayOf(Manifest.permission.ACCESS_FINE_LOCATION, Manifest.permission.ACCESS_COARSE_LOCATION)
    }

    private fun blePermissions(): Array<String> = if (Build.VERSION.SDK_INT >= 31) {
        arrayOf(Manifest.permission.BLUETOOTH_SCAN, Manifest.permission.BLUETOOTH_CONNECT)
    } else wifiPermissions()

    private fun withPermissions(permissions: Array<String>, action: () -> Unit) {
        val needed = permissions.filter { checkSelfPermission(it) != PackageManager.PERMISSION_GRANTED }
        if (needed.isEmpty()) handle(action) else {
            pendingPermissionAction = action
            requestPermissions(needed.toTypedArray(), NEARBY_PERMISSION)
        }
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != NEARBY_PERMISSION) return
        val action = pendingPermissionAction
        pendingPermissionAction = null
        if (grantResults.isNotEmpty() && grantResults.all { it == PackageManager.PERMISSION_GRANTED }) {
            action?.let(::handle)
        } else {
            setWirelessStatus("Android did not grant the required nearby-device or precise location permission.")
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        outState.putString("address", address.value())
        outState.putString("fingerprint", fingerprint.value())
        outState.putString("transferId", transferId.value())
        outState.putString("pendingSourceFingerprint", pendingSourceFingerprint)
        outState.putString("verifiedFile", verifiedFile?.absolutePath)
    }

    override fun onDestroy() {
        worker.shutdownNow()
        discovery.close()
        wireless.close()
        super.onDestroy()
    }

    private fun setWirelessStatus(text: String) { status.text = text }

    private fun setOperation(text: String) { operation.text = text }

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()

    private fun column() = LinearLayout(this).apply {
        orientation = LinearLayout.VERTICAL
        content.addView(this)
    }

    private fun heading(text: String, size: Float = 21f) = label(text).apply {
        textSize = size
        setPadding(0, dp(15), 0, dp(4))
        isAccessibilityHeading = true
    }

    private fun label(value: String) = TextView(this).apply {
        text = value
        textSize = 15f
        setPadding(0, dp(4), 0, dp(4))
        content.addView(this)
    }

    private fun field(
        label: String,
        input: Int = InputType.TYPE_CLASS_TEXT,
        parent: LinearLayout = content,
    ): EditText = EditText(this).apply {
        id = View.generateViewId()
        setSingleLine(true)
        inputType = input
        isSaveEnabled = false
        importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
        val inputId = id
        val caption = TextView(this@MainActivity).apply {
            text = label
            labelFor = inputId
        }
        parent.addView(caption)
        parent.addView(this)
    }

    private fun button(text: String, parent: LinearLayout = content, action: () -> Unit) = Button(this).apply {
        this.text = text
        isAllCaps = false
        setOnClickListener { handle(action) }
        parent.addView(this)
    }

    private fun testButton(text: String, action: () -> Unit) = button(text, action = action).also { testButtons.add(it) }

    private fun EditText.value(): String = text.toString().trim()

    private data class ConnectionOptions(val address: HttpUrl, val fingerprint: String, val network: Network?) {
        fun open(token: String? = null) = PocketDriveApi(address, fingerprint, network, token)
    }

    companion object {
        private const val NEARBY_PERMISSION = 200
        private const val PICK_SOURCE = 201
        private const val SAVE_DOWNLOAD = 202
    }
}
