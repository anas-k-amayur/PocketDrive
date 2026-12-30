package com.pocketdrive.mobile.transport

import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.MessageDigest
import javax.net.ssl.SSLException

class PocketDriveApiTest {
    @Test fun `authenticated region resume and location revision calls`() {
        withServer { server, certificate ->
            val id = "b".repeat(64)
            val token = "c".repeat(64)
            server.enqueue(json("""{"items":[],"next":null}"""))
            server.enqueue(MockResponse().setResponseCode(206).setBody("tail").setHeader("Content-Range","bytes 8-11/12"))
            server.enqueue(json("""{"version":1,"enabled":true}"""))
            server.enqueue(json("""{"next":19,"items":[],"hasMore":false}"""))
            server.enqueue(MockResponse().setResponseCode(409))
            PocketDriveApi(server.url("/"),fingerprint(certificate),null,token).use { api ->
                assertThrows(IllegalArgumentException::class.java) { api.mapContent("../bad",0) }
                api.mapPackages(null)
                api.mapContent(id,8).use { assertEquals("tail",it.body!!.string()) }
                assertEquals(1,api.placeCapabilities().getInt("version"))
                assertEquals(19L,api.placeChanges(19).getLong("next"))
                assertEquals(409,assertThrows(ApiFailure::class.java) {
                    api.updatePlace("3f66ef82-03f2-4776-b80b-e81d215abf4b",
                        org.json.JSONObject().put("baseRevision",19).put("action","hidden"))
                }.status)
            }
            val requests = List(5) { server.takeRequest() }
            requests.forEach { assertEquals("Bearer $token",it.getHeader("Authorization")) }
            assertEquals("/api/v1/maps/packages/$id/content",requests[1].path)
            assertEquals("bytes=8-",requests[1].getHeader("Range"))
            assertEquals("/api/v1/places/changes?after=19&limit=100",requests[3].path)
            assertEquals("POST",requests.last().method)
        }
    }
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

    @Test
    fun `reads multi-location storage folders and optional destinationId`() {
        withServer { server, certificate ->
            val locId = "11111111-1111-4111-8111-111111111111"
            val folderId = "22222222-2222-4222-8222-222222222222"
            val transferId = "3f66ef82-03f2-4776-b80b-e81d215abf4b"
            server.enqueue(json("""{"offset":0,"limit":30,"total":1,"hasMore":false,"locations":[{"id":"$locId","name":"Disk X","kind":"removable_disk","available":false,"health":"disconnected","isSelected":true}]}"""))
            server.enqueue(json("""{"offset":0,"limit":30,"total":1,"hasMore":false,"folders":[{"folderId":"$folderId","profileId":"$folderId","profileName":"Anas","displayName":"Pixel 9"}]}"""))
            server.enqueue(json("""{"id":"$transferId","size":4,"sha256":"${"a".repeat(64)}","chunkSize":4194304,"receivedBytes":0,"state":"uploading","destinationId":"$locId"}"""))
            PocketDriveApi(server.url("/"), fingerprint(certificate), null, "b".repeat(64)).use { api ->
                val locs = api.locations()
                assertEquals("disconnected", locs.getJSONArray("locations").getJSONObject(0).getString("health"))
                val flds = api.folders()
                assertEquals("Anas", flds.getJSONArray("folders").getJSONObject(0).getString("profileName"))
                val status = api.inspect(transferId)
                assertEquals(locId, status.destinationId)
            }
        }
    }

    @Test
    fun `cached manifest requires a specific drive and preserves offline status`() {
        withServer { server, certificate ->
            val drive = "33333333-3333-4333-8333-333333333333"
            server.enqueue(json("""{"destinationId":"$drive","available":false,"metadataOnly":true,"nextRevision":5,"hasMore":false,"entries":[]}"""))
            PocketDriveApi(server.url("/"), fingerprint(certificate), null, "b".repeat(64)).use { api ->
                assertTrue(runCatching { api.manifest(0,false,allowCached=true) }.isFailure)
                val result = api.manifest(0,false,drive,allowCached=true)
                assertTrue(result.getBoolean("metadataOnly"))
                assertTrue(!result.getBoolean("available"))
                assertTrue(server.takeRequest().path!!.endsWith("locationId=$drive&allowCached=true"))
            }
        }
    }

    @Test
    fun `sends explicit backup delete targets and parses mixed outcomes`() {
        withServer { server, certificate ->
            val r1 = "11111111-1111-4111-8111-111111111111"
            val r2 = "22222222-2222-4222-8222-222222222222"
            val locX = "33333333-3333-4333-8333-333333333333"
            val locY = "44444444-4444-4444-8444-444444444444"
            server.enqueue(json("""{
                "deletedCount":1,"unavailableCount":1,"conflictCount":0,"notFoundCount":0,"failedCount":0,
                "results":[
                    {"replicaId":"$r1","assetId":"$r1","locationId":"$locX","status":"deleted","fileRemoved":true,"sharedFilePreserved":false,"alreadyAbsent":false,"remainingReplicaCount":0,"message":"Deleted"},
                    {"replicaId":"$r2","assetId":"$r2","locationId":"$locY","status":"unavailable","fileRemoved":false,"sharedFilePreserved":false,"alreadyAbsent":false,"remainingReplicaCount":1,"message":"Offline"}
                ]
            }"""))
            server.enqueue(json("""{"destinationId":"$locX","available":true,"nextRevision":5,"hasMore":false,"entries":[]}"""))
            PocketDriveApi(server.url("/"), fingerprint(certificate), null, "b".repeat(64)).use { api ->
                val res = api.deleteBackups(listOf(r1 to locX, r2 to locY))
                assertEquals(1, res.getInt("deletedCount"))
                assertEquals(1, res.getInt("unavailableCount"))
                val m = api.manifest(after = 2, reconcile = true, locationId = locX)
                assertEquals(5L, m.getLong("nextRevision"))
            }
            val delReq = server.takeRequest()
            assertEquals("POST", delReq.method)
            assertEquals("/api/v1/backup/delete", delReq.path)
            val manReq = server.takeRequest()
            assertEquals("/api/v1/backup/manifest?after=2&limit=30&reconcile=true&locationId=$locX", manReq.path)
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
