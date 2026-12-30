package com.pocketdrive.mobile.transport

import android.net.Network
import okhttp3.ConnectionSpec
import okhttp3.Dns
import okhttp3.HttpUrl
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import org.json.JSONObject
import java.io.Closeable
import java.io.IOException
import java.net.Proxy
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLPeerUnverifiedException
import javax.net.ssl.X509TrustManager

const val DEFAULT_PORT = 47821
private val jsonMediaType = "application/json; charset=utf-8".toMediaType()
private val byteMediaType = "application/octet-stream".toMediaType()
private val fingerprintPattern = Regex("[0-9a-f]{64}")
private val transferIdPattern = Regex("[0-9a-f]{32}|[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}", RegexOption.IGNORE_CASE)

fun normalizeFingerprint(value: String): String = value.trim().replace(":", "").lowercase().also {
    require(it.matches(fingerprintPattern)) { "Enter the certificate SHA-256 shown on the Windows computer." }
}

fun parseEndpoint(value: String): HttpUrl {
    val address = value.trim()
    val uri = if (address.startsWith("https://", ignoreCase = true)) address else "https://$address"
    val endpoint = uri.toHttpUrlOrNull()
    require(endpoint != null && endpoint.isHttps && endpoint.encodedPath == "/" &&
        endpoint.query == null && endpoint.fragment == null &&
        endpoint.username.isEmpty() && endpoint.password.isEmpty()) {
        "Enter a Windows host address with an optional port, for example 192.168.0.10:47821."
    }
    val authority = uri.substringAfter("://").removeSuffix("/")
    val hasExplicitPort = authority.substringAfterLast(']').contains(':')
    return if (hasExplicitPort) endpoint else endpoint.newBuilder().port(DEFAULT_PORT).build()
}

fun validateTransferId(value: String): String = value.trim().also {
    require(it.matches(transferIdPattern)) { "Enter the transfer ID displayed by PocketDrive." }
}

fun ByteArray.hexDigest(): String = joinToString("") { "%02x".format(it) }

data class PairingResult(val deviceId: String, val token: String)

data class TransferStatus(
    val id: String,
    val size: Long,
    val sha256: String,
    val chunkSize: Int,
    val receivedBytes: Long,
    val state: String,
    val destinationId: String? = null,
) {
    companion object {
        fun from(json: JSONObject): TransferStatus {
            val id = validateTransferId(json.getString("id"))
            val size = json.getLong("size")
            val digest = normalizeFingerprint(json.getString("sha256"))
            val chunk = json.getInt("chunkSize")
            val received = json.getLong("receivedBytes")
            val state = json.getString("state")
            val destination = if (json.has("destinationId") && !json.isNull("destinationId")) {
                json.optString("destinationId").takeIf { it.isNotBlank() }
            } else null
            if (size < 0 || chunk !in 1..(16 * 1024 * 1024) ||
                received !in 0L..size || (received != size && received % chunk != 0L) ||
                state !in setOf("uploading", "complete", "canceled") ||
                (state == "complete" && received != size)) {
                throw IOException("Windows returned invalid transfer state.")
            }
            return TransferStatus(id, size, digest, chunk, received, state, destination)
        }
    }
}

class ApiFailure(val status: Int) : IOException(
    when (status) {
        401, 403 -> "Windows refused access. Check pairing or generate a new code."
        404 -> "Windows could not find this transfer."
        408 -> "The Windows server timed out while waiting for the upload."
        409 -> "The backup destination or transfer state changed. Reconnect and try again."
        422 -> "Windows could not verify the uploaded file SHA-256."
        429 -> "Too many requests. Wait briefly before trying again."
        502, 504 -> "The Windows server is temporarily unreachable."
        503 -> "The backup destination is unavailable."
        507 -> "The backup destination is low on space."
        else -> "Windows returned HTTP $status."
    },
)

class PocketDriveApi(
    private val endpoint: HttpUrl,
    fingerprint: String,
    network: Network?,
    private val token: String?,
    connectTimeoutSeconds: Long = 8,
) : Closeable, com.pocketdrive.mobile.backup.TransferClient {
    private val trust = PinnedServerTrust(fingerprint)
    private val client = OkHttpClient.Builder().apply {
        val tls = SSLContext.getInstance("TLS")
        tls.init(null, arrayOf(trust), null)
        sslSocketFactory(tls.socketFactory, trust)
        // Across Wi-Fi interfaces the IP can change. An exact user-verified certificate
        // identifies the server in both callbacks, independently of its network address.
        hostnameVerifier { _, session ->
            try {
                val peer = session.peerCertificates.firstOrNull() as? X509Certificate
                peer != null && trust.matches(peer)
            } catch (_: SSLPeerUnverifiedException) {
                false
            }
        }
        connectionSpecs(listOf(ConnectionSpec.MODERN_TLS))
        followRedirects(false)
        followSslRedirects(false)
        retryOnConnectionFailure(false)
        proxy(Proxy.NO_PROXY)
        connectTimeout(connectTimeoutSeconds, TimeUnit.SECONDS)
        readTimeout(60, TimeUnit.SECONDS)
        writeTimeout(60, TimeUnit.SECONDS)
        callTimeout(120, TimeUnit.SECONDS)
        if (network != null) {
            socketFactory(network.socketFactory)
            dns(object : Dns {
                override fun lookup(hostname: String) = network.getAllByName(hostname).toList()
            })
        }
    }.build()
    private val integrityClient = client.newBuilder()
        .readTimeout(15, TimeUnit.MINUTES)
        .writeTimeout(60, TimeUnit.SECONDS)
        .callTimeout(0, TimeUnit.SECONDS)
        .build()

    fun health(): String = json(request("server/health", authenticated = false)).getString("status")

    fun serverInfo(): JSONObject = json(request("server/info", authenticated = false))

    fun storage(): JSONObject = json(request("storage"))

    fun placeCapabilities(): JSONObject = json(request("places/capabilities"))

    fun placeChanges(after: Long): JSONObject = json(request("places/changes?after=$after&limit=100"))

    fun updatePlace(assetId: String, edit: JSONObject): JSONObject =
        json(request("places/media/${validateTransferId(assetId)}/location").post(edit.body()))

    fun mapPackages(after: String?): JSONObject {
        require(after == null || after.matches(Regex("[0-9a-f]{64}")))
        return json(request("maps/packages" + (after?.let { "?after=$it" } ?: "")))
    }

    fun mapContent(id: String, offset: Long): Response {
        require(id.matches(Regex("[0-9a-f]{64}")) && offset >= 0)
        return execute(request("maps/packages/$id/content").header("Range", "bytes=$offset-"), integrityClient)
    }

    fun locations(offset: Int = 0, limit: Int = 30): JSONObject =
        json(request("storage/locations?offset=$offset&limit=$limit"))

    fun folders(offset: Int = 0, limit: Int = 30): JSONObject =
        json(request("folders?offset=$offset&limit=$limit"))

    fun mediaLocations(id: String): JSONObject =
        json(request("media/${validateTransferId(id)}/locations"))

    fun manifest(after: Long, reconcile: Boolean, locationId: String? = null, allowCached: Boolean = false): JSONObject {
        val locQuery = locationId?.takeIf { it.isNotBlank() }?.let { "&locationId=${validateTransferId(it)}" }.orEmpty()
        require(!allowCached || locQuery.isNotEmpty())
        val cached = if (allowCached) "&allowCached=true" else ""
        return json(request("backup/manifest?after=$after&limit=30&reconcile=$reconcile$locQuery$cached"), reconcile)
    }

    fun mediaList(
        after: Long = 0,
        limit: Int = 100,
        includeOffline: Boolean = true,
        includeMissing: Boolean = true,
    ): JSONObject = json(
        request("media?after=$after&limit=$limit&includeOffline=$includeOffline&includeMissing=$includeMissing"),
    )

    fun verify(id: String, destination: String): JSONObject = json(request("backup/verify")
        .post(JSONObject().put("id", validateTransferId(id)).put("destinationId", destination).body()), true)

    fun deleteBackups(targets: List<Pair<String, String>>): JSONObject {
        val array = org.json.JSONArray()
        for ((replicaId, locationId) in targets) {
            array.put(
                JSONObject()
                    .put("replicaId", validateTransferId(replicaId))
                    .put("locationId", validateTransferId(locationId)),
            )
        }
        return json(request("backup/delete").post(JSONObject().put("targets", array).body()), true)
    }

    fun pair(code: String, name: String): PairingResult {
        val body = JSONObject().put("code", code).put("deviceName", name)
        val response = json(request("pairing/verify", authenticated = false).post(body.body()))
        val token = normalizeFingerprint(response.getString("token"))
        return PairingResult(response.getString("deviceId"), token)
    }

    fun echo(message: String): String = json(request("poc/echo")
        .post(JSONObject().put("message", message).body())).getString("message")

    fun create(size: Long, sha256: String): TransferStatus = status(request("transfers")
        .post(JSONObject().put("size", size).put("sha256", sha256).body()))

    override fun create(size: Long, sha256: String, media: JSONObject): TransferStatus = status(request("transfers")
        .post(JSONObject().put("size", size).put("sha256", sha256).put("media", media).body()))

    override fun inspect(id: String): TransferStatus = status(request("transfers/${validateTransferId(id)}"))

    override fun upload(id: String, index: Long, bytes: ByteArray, count: Int): TransferStatus =
        status(request("transfers/${validateTransferId(id)}/chunks/$index")
            .put(bytes.toRequestBody(byteMediaType, 0, count)))

    override fun complete(id: String): TransferStatus = TransferStatus.from(json(
        request("transfers/${validateTransferId(id)}/complete").post(ByteArray(0).toRequestBody()), true))

    override fun cancel(id: String): TransferStatus = status(request("transfers/${validateTransferId(id)}/cancel")
        .post(ByteArray(0).toRequestBody()))

    fun media(id: String, stream: Boolean = false, range: String? = null): Response {
        val action = if (stream) "stream" else "download"
        return execute(request("media/${validateTransferId(id)}/$action").apply {
            header("Accept-Encoding", "identity")
            if (range != null) header("Range", range)
        })
    }

    fun thumbnail(id: String): Response = execute(request("media/${validateTransferId(id)}/thumbnail"))

    fun download(id: String, offset: Long): Response {
        val request = request("transfers/${validateTransferId(id)}/download")
            .header("Accept-Encoding", "identity")
        if (offset > 0) request.header("Range", "bytes=$offset-")
        return execute(request)
    }

    private fun request(path: String, authenticated: Boolean = true): Request.Builder {
        val url = endpoint.newBuilder().addPathSegments("api/v1/${path.substringBefore('?')}").apply {
            if ('?' in path) encodedQuery(path.substringAfter('?'))
        }.build()
        return Request.Builder().url(url).apply {
            if (authenticated) {
                check(token != null) { "Pair with Windows to access its backup." }
                header("Authorization", "Bearer $token")
            }
        }
    }

    private fun status(request: Request.Builder): TransferStatus = TransferStatus.from(json(request))

    private fun json(request: Request.Builder, integrityCheck: Boolean = false): JSONObject =
        execute(request, if (integrityCheck) integrityClient else client).use { response ->
            val body = response.body ?: throw IOException("Windows returned an empty response.")
            val source = body.source()
            if (source.request(131_073)) throw IOException("Windows returned an oversized response.")
            val text = source.readUtf8()
            if (text.isBlank()) throw java.io.EOFException("Unexpected end of stream: empty response from Windows.")
            JSONObject(text)
        }

    private fun execute(request: Request.Builder, transport: OkHttpClient = client): Response {
        val response = transport.newCall(request.build()).execute()
        if (response.isSuccessful) return response
        response.close()
        throw ApiFailure(response.code)
    }

    private fun JSONObject.body() = toString().toRequestBody(jsonMediaType)

    override fun close() {
        client.dispatcher.cancelAll()
        client.connectionPool.evictAll()
    }
}

private class PinnedServerTrust(fingerprint: String) : X509TrustManager {
    private val fingerprintBytes = normalizeFingerprint(fingerprint).chunked(2)
        .map { it.toInt(16).toByte() }.toByteArray()

    fun matches(certificate: X509Certificate): Boolean = MessageDigest.isEqual(
        fingerprintBytes, MessageDigest.getInstance("SHA-256").digest(certificate.encoded),
    )

    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val leaf = chain?.firstOrNull() ?: throw CertificateException("Windows did not present a certificate.")
        leaf.checkValidity()
        if (!matches(leaf)) throw CertificateException("Windows certificate SHA-256 does not match the trusted value.")
    }

    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        throw CertificateException("PocketDrive Mobile does not accept TLS clients.")
    }

    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
}
