package com.pocketdrive.mobile.transport

import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.security.MessageDigest
import javax.net.ssl.SSLException

class PocketDriveApiTest {
    @Test
    fun `parses local endpoints and rejects URL credentials or resource paths`() {
        assertEquals(DEFAULT_PORT, parseEndpoint("192.168.0.5").port)
        assertEquals(48000, parseEndpoint("https://[fd00::1]:48000").port)
        assertEquals("fd00::1", parseEndpoint("[fd00::1]").host)
        assertThrows(IllegalArgumentException::class.java) { parseEndpoint("http://192.168.0.5") }
        assertThrows(IllegalArgumentException::class.java) { parseEndpoint("someone@192.168.0.5") }
        assertThrows(IllegalArgumentException::class.java) { parseEndpoint("192.168.0.5/file") }
    }

    @Test
    fun `exact pinned leaf allows a local address and sends the bearer only after TLS`() {
        withServer { server, certificate ->
            val token = "a".repeat(64)
            server.enqueue(json("""{"message":"test"}"""))
            PocketDriveApi(server.url("/"), fingerprint(certificate), null, token).use {
                assertEquals("test", it.echo("test"))
            }
            val request = server.takeRequest()
            assertEquals("/api/v1/poc/echo", request.path)
            assertEquals("Bearer $token", request.getHeader("Authorization"))
        }
    }

    @Test
    fun `mismatched certificate is rejected before credentials are sent`() {
        withServer { server, _ ->
            PocketDriveApi(server.url("/"), "0".repeat(64), null, "a".repeat(64)).use {
                assertThrows(SSLException::class.java) { it.echo("test") }
            }
            assertEquals(0, server.requestCount)
        }
    }

    @Test
    fun `server redirect cannot forward the authenticated request`() {
        withServer { server, certificate ->
            server.enqueue(MockResponse().setResponseCode(302).setHeader("Location", server.url("/redirected")))
            PocketDriveApi(server.url("/"), fingerprint(certificate), null, "a".repeat(64)).use {
                assertEquals(302, assertThrows(ApiFailure::class.java) { it.echo("test") }.status)
            }
            assertEquals(1, server.requestCount)
        }
    }

    @Test
    fun `uploads exact chunk bytes and downloads with an explicit range`() {
        withServer { server, certificate ->
            val id = "3f66ef82-03f2-4776-b80b-e81d215abf4b"
            val data = byteArrayOf(1, 2, 3, 4)
            val sha256 = "a".repeat(64)
            server.enqueue(json("""{"id":"$id","size":4,"sha256":"$sha256","chunkSize":4194304,"receivedBytes":4,"state":"uploading"}"""))
            server.enqueue(MockResponse().setResponseCode(206).setHeader("Content-Range", "bytes 2-3/4").setBody("cd"))
            PocketDriveApi(server.url("/"), fingerprint(certificate), null, "b".repeat(64)).use {
                assertEquals(4L, it.upload(id, 0, data, data.size).receivedBytes)
                it.download(id, 2).use { download -> assertEquals("cd", download.body?.string()) }
            }
            val uploaded = server.takeRequest()
            assertEquals("4", uploaded.getHeader("Content-Length"))
            assertEquals(data.toList(), uploaded.body.readByteArray().toList())
            val downloaded = server.takeRequest()
            assertEquals("bytes=2-", downloaded.getHeader("Range"))
            assertEquals("identity", downloaded.getHeader("Accept-Encoding"))
        }
    }

    private fun withServer(test: (MockWebServer, HeldCertificate) -> Unit) {
        val certificate = HeldCertificate.Builder().commonName("pocketdrive-test.invalid").build()
        val key = HandshakeCertificates.Builder().heldCertificate(certificate).build()
        MockWebServer().use { server ->
            server.useHttps(key.sslSocketFactory(), false)
            server.start()
            test(server, certificate)
        }
    }

    private fun fingerprint(certificate: HeldCertificate) = MessageDigest.getInstance("SHA-256")
        .digest(certificate.certificate.encoded).hexDigest()

    private fun json(body: String) = MockResponse().setHeader("Content-Type", "application/json").setBody(body)
}
