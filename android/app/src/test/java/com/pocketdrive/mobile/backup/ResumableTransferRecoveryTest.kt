package com.pocketdrive.mobile.backup

import com.pocketdrive.mobile.transport.ApiFailure
import com.pocketdrive.mobile.transport.PocketDriveApi
import com.pocketdrive.mobile.transport.hexDigest
import okhttp3.mockwebserver.Dispatcher
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.RecordedRequest
import okhttp3.mockwebserver.SocketPolicy
import okhttp3.tls.HandshakeCertificates
import okhttp3.tls.HeldCertificate
import org.json.JSONObject
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.EOFException
import java.io.IOException
import java.net.ConnectException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import javax.net.ssl.SSLException
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLPeerUnverifiedException

class ResumableTransferRecoveryTest {
    private val chunkSize = 4 * 1024 * 1024
    private val destId = "11111111-1111-4111-8111-111111111111"
    private val token = "b".repeat(64)

    @Test
    fun `classifies network server security and permanent failures accurately`() {
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(SocketException("Connection reset")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(ConnectException("Failed to connect")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(SocketTimeoutException("timeout")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(UnknownHostException("offline")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(EOFException("unexpected end of stream")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(IOException("Software caused connection abort")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(SSLException("Read error: Connection reset by peer")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(SSLHandshakeException("abort").apply { initCause(EOFException()) }))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(SSLHandshakeException("Remote host terminated the handshake")))
        assertEquals(FailureKind.RETRYABLE_NETWORK, TransferFailureClassifier.classify(SSLHandshakeException("Connection closed by peer")))
        assertEquals(FailureKind.SECURITY_OR_AUTH, TransferFailureClassifier.classify(SSLHandshakeException("Trust anchor for certification path not found")))

        assertEquals(FailureKind.RETRYABLE_SERVER, TransferFailureClassifier.classify(ApiFailure(408)))
        assertEquals(FailureKind.RETRYABLE_SERVER, TransferFailureClassifier.classify(ApiFailure(429)))
        assertEquals(FailureKind.RETRYABLE_SERVER, TransferFailureClassifier.classify(ApiFailure(502)))
        assertEquals(FailureKind.RETRYABLE_SERVER, TransferFailureClassifier.classify(ApiFailure(503)))
        assertEquals(FailureKind.RETRYABLE_SERVER, TransferFailureClassifier.classify(ApiFailure(504)))
        assertEquals(FailureKind.RETRYABLE_SERVER, TransferFailureClassifier.classify(ApiFailure(507)))
        assertEquals(FailureKind.DESTINATION_CONFLICT, TransferFailureClassifier.classify(ApiFailure(409)))
        assertEquals(FailureKind.CHECKSUM_MISMATCH, TransferFailureClassifier.classify(ApiFailure(422)))

        assertEquals(FailureKind.SECURITY_OR_AUTH, TransferFailureClassifier.classify(ApiFailure(401)))
        assertEquals(FailureKind.SECURITY_OR_AUTH, TransferFailureClassifier.classify(ApiFailure(403)))
        assertEquals(FailureKind.SECURITY_OR_AUTH, TransferFailureClassifier.classify(CertificateException("bad cert")))
        assertEquals(FailureKind.SECURITY_OR_AUTH, TransferFailureClassifier.classify(SSLPeerUnverifiedException("mismatch")))
        assertEquals(FailureKind.SECURITY_OR_AUTH, TransferFailureClassifier.classify(SSLHandshakeException("certificate verify failed")))
        assertEquals(FailureKind.SECURITY_OR_AUTH, TransferFailureClassifier.classify(SecurityException("denied")))

        assertEquals(FailureKind.PERMANENT, TransferFailureClassifier.classify(EOFException("This file changed during backup.")))
        assertEquals(FailureKind.PERMANENT, TransferFailureClassifier.classify(IOException("This media is unavailable.")))
        assertEquals(FailureKind.PERMANENT, TransferFailureClassifier.classify(IOException("Allow access to media location metadata to back up original bytes.")))
        assertEquals(FailureKind.PERMANENT, TransferFailureClassifier.classify(ApiFailure(400)))
    }

    @Test
    fun `backoff grows exponentially with bounded jitter and cap`() {
        val low = RetryBackoff(initialDelayMs = 1_000L, maxDelayMs = 10_000L, jitterFraction = 0.25, random = { 0.0 })
        val mid = RetryBackoff(initialDelayMs = 1_000L, maxDelayMs = 10_000L, jitterFraction = 0.25, random = { 0.5 })
        val high = RetryBackoff(initialDelayMs = 1_000L, maxDelayMs = 10_000L, jitterFraction = 0.25, random = { 1.0 })

        assertEquals(750L, low.delayForAttempt(1))
        assertEquals(1_000L, mid.delayForAttempt(1))
        assertEquals(1_250L, high.delayForAttempt(1))

        assertEquals(2_000L, mid.delayForAttempt(2))
        assertEquals(4_000L, mid.delayForAttempt(3))
        assertEquals(8_000L, mid.delayForAttempt(4))
        assertEquals(10_000L, mid.delayForAttempt(5))
        assertEquals(10_000L, high.delayForAttempt(10))
        assertEquals(7_500L, low.delayForAttempt(10))
    }

    @Test
    fun `large multi chunk upload survives wifi disconnect and reconnect without restarting from zero`() {
        val payload = syntheticBytes(10 * 1024 * 1024) // 10 MiB = 3 chunks (4 + 4 + 2 MiB)
        val item = uploadItem("ext:large1", "video.mp4", payload.size.toLong())
        val serverState = SimulatedTransferServerState(destId)
        val wifiUp = AtomicBoolean(true)
        val observedPhases = mutableListOf<TransferSessionPhase>()

        // Disconnect once chunk 1 (index 1) is attempted; drop network flag right before failing.
        serverState.beforeChunkPut = { index, _, _ ->
            if (index == 1L && serverState.injectedFailures.getAndIncrement() == 0) {
                wifiUp.set(false)
                MockResponse().setSocketPolicy(SocketPolicy.DISCONNECT_AFTER_REQUEST)
            } else null
        }

        val store = InMemoryUploadRecordStore().apply {
            save(queuedRecord(item))
        }
        val cert = newCert()
        newMockServer(cert, serverState).use { server ->
            val coordinator = ResumableUploadCoordinator(
                backoff = RetryBackoff(initialDelayMs = 10L, maxDelayMs = 50L, jitterFraction = 0.0),
                maxActiveWaitMs = 5_000L,
                sleepFn = { _, _, _ ->
                    // Simulate Wi-Fi coming back during backoff wait.
                    wifiUp.set(true)
                    false
                },
                isNetworkAvailable = wifiUp::get,
            )

            val result = coordinator.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { store },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
                onSnapshot = { observedPhases.add(it.phase) },
            )

            assertEquals("Unexpected outcome (error=${result.errorMessage})", UploadRunOutcome.COMPLETED, result.outcome)
            assertEquals(1, result.completedCount)
            assertEquals(0, result.failedCount)
            assertEquals(1, serverState.createCalls.get())
            assertTrue(serverState.inspectCalls.get() >= 1)
            // Chunk 0 must be uploaded EXACTLY once (never restarted from 0!).
            assertEquals(1, serverState.uploadedChunkCounts[0L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[1L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[2L]?.get())
            assertTrue(observedPhases.contains(TransferSessionPhase.WAITING_FOR_NETWORK))
            assertTrue(observedPhases.contains(TransferSessionPhase.VERIFYING))
            assertEquals(BackupStatus.BACKED_UP, store.record(item.key)?.status)
            val savedJob = serverState.jobsById.values.single()
            assertEquals("complete", savedJob.state)
            assertArrayEquals(payload, savedJob.bytes.copyOf(savedJob.receivedBytes.toInt()))
            assertEquals(sha256(payload), savedJob.sha256)
        }
    }

    @Test
    fun `windows server restart during upload recovers committed offset on new endpoint`() {
        val payload = syntheticBytes(9 * 1024 * 1024) // 3 chunks (4 + 4 + 1 MiB)
        val item = uploadItem("ext:restart1", "clip.mp4", payload.size.toLong())
        val serverState = SimulatedTransferServerState(destId)
        val store = InMemoryUploadRecordStore().apply { save(queuedRecord(item)) }
        val cert = newCert()
        val server1 = newMockServer(cert, serverState)
        val restartedServerRef = arrayOfNulls<MockWebServer>(1)
        val connectAttempt = AtomicInteger(0)
        val phases = mutableListOf<TransferSessionPhase>()

        // Simulate Windows server crashing immediately after committing chunk 0.
        serverState.afterChunkCommit = { index, _ ->
            if (index == 0L && serverState.injectedFailures.getAndIncrement() == 0) {
                Thread { runCatching { server1.shutdown() } }.start()
            }
        }

        try {
            val coordinator = ResumableUploadCoordinator(
                backoff = RetryBackoff(initialDelayMs = 10L, maxDelayMs = 30L, jitterFraction = 0.0),
                maxActiveWaitMs = 5_000L,
                sleepFn = { _, _, _ -> false },
                isNetworkAvailable = { true },
            )
            val result = coordinator.run(
                initialSession = null,
                connect = {
                    val attempt = connectAttempt.getAndIncrement()
                    if (attempt == 0) {
                        mockSession(server1, cert, destId)
                    } else if (attempt == 1) {
                        // First reconnect attempt happens while Windows server is still restarting.
                        throw ConnectException("Connection refused")
                    } else {
                        val srv2 = restartedServerRef[0] ?: newMockServer(cert, serverState).also { restartedServerRef[0] = it }
                        mockSession(srv2, cert, destId)
                    }
                },
                recordStoreFor = { store },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
                onSnapshot = { phases.add(it.phase) },
            )

            assertEquals("Unexpected outcome (error=${result.errorMessage})", UploadRunOutcome.COMPLETED, result.outcome)
            assertTrue(phases.contains(TransferSessionPhase.WAITING_FOR_SERVER))
            assertEquals(1, serverState.createCalls.get())
            assertEquals(1, serverState.uploadedChunkCounts[0L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[1L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[2L]?.get())
            assertEquals(BackupStatus.BACKED_UP, store.record(item.key)?.status)
            assertEquals(sha256(payload), serverState.jobsById.values.single().sha256)
        } finally {
            runCatching { server1.shutdown() }
            runCatching { restartedServerRef[0]?.shutdown() }
        }
    }

    @Test
    fun `process termination and recovery preserves committed offset and avoids duplicate transfers`() {
        val payload = syntheticBytes(9 * 1024 * 1024)
        val item = uploadItem("ext:proc1", "big.mp4", payload.size.toLong())
        val serverState = SimulatedTransferServerState(destId)
        val persistentStore = InMemoryUploadRecordStore().apply { save(queuedRecord(item)) }
        val cert = newCert()

        // Kill process simulation after chunk 0 commits by dropping chunk 1 and using maxActiveWaitMs = 0.
        serverState.beforeChunkPut = { index, _, _ ->
            if (index == 1L && serverState.injectedFailures.getAndIncrement() == 0) {
                MockResponse().setSocketPolicy(SocketPolicy.DISCONNECT_AFTER_REQUEST)
            } else null
        }

        newMockServer(cert, serverState).use { server ->
            // Process 1
            val firstRunner = ResumableUploadCoordinator(maxActiveWaitMs = 0L)
            val firstResult = firstRunner.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { persistentStore },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
            )
            assertEquals("Unexpected outcome (error=${firstResult.errorMessage})", UploadRunOutcome.HANDOFF_TO_BACKGROUND, firstResult.outcome)
            val persisted = persistentStore.record(item.key)
            assertNotNull(persisted)
            assertEquals(chunkSize.toLong(), persisted!!.progress)
            assertNotNull(persisted.operation)
            assertNotNull(persisted.transfer)
            val originalOp = persisted.operation
            val originalTransfer = persisted.transfer

            // Process 2 (fresh coordinator instance simulating Android restarting the process)
            val secondRunner = ResumableUploadCoordinator(maxActiveWaitMs = 5_000L)
            val secondResult = secondRunner.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { persistentStore },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
            )
            assertEquals(UploadRunOutcome.COMPLETED, secondResult.outcome)
            assertEquals(1, serverState.createCalls.get())
            assertTrue(serverState.inspectCalls.get() >= 1)
            assertEquals(originalTransfer, serverState.jobsById.keys.single())
            assertEquals(originalOp, serverState.jobsById.values.single().operationId)
            assertEquals(1, serverState.uploadedChunkCounts[0L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[1L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[2L]?.get())
            assertEquals(BackupStatus.BACKED_UP, persistentStore.record(item.key)?.status)
            assertNull(persistentStore.record(item.key)?.transfer)
        }
    }

    @Test
    fun `pause and resume preserves progress and resumes from exact chunk`() {
        val payload = syntheticBytes(9 * 1024 * 1024)
        val item = uploadItem("ext:pause1", "movie.mp4", payload.size.toLong())
        val serverState = SimulatedTransferServerState(destId)
        val store = InMemoryUploadRecordStore().apply { save(queuedRecord(item)) }
        val cert = newCert()
        val control1 = TransferControl()

        newMockServer(cert, serverState).use { server ->
            val coordinator = ResumableUploadCoordinator(maxActiveWaitMs = 5_000L)
            val pausedResult = coordinator.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { store },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
                control = control1,
                onRecordUpdated = { row ->
                    if (row.progress == chunkSize.toLong()) {
                        control1.requestPause()
                    }
                },
            )
            assertEquals(UploadRunOutcome.PAUSED, pausedResult.outcome)
            val pausedRow = store.record(item.key)!!
            assertEquals(BackupStatus.PAUSED, pausedRow.status)
            assertEquals(chunkSize.toLong(), pausedRow.progress)
            assertNotNull(pausedRow.transfer)
            assertNotNull(pausedRow.operation)

            // Resume with a brand-new TransferControl.
            val resumedResult = coordinator.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { store },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
                control = TransferControl(),
            )
            assertEquals(UploadRunOutcome.COMPLETED, resumedResult.outcome)
            assertEquals(1, serverState.createCalls.get())
            assertEquals(1, serverState.uploadedChunkCounts[0L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[1L]?.get())
            assertEquals(1, serverState.uploadedChunkCounts[2L]?.get())
            assertEquals(BackupStatus.BACKED_UP, store.record(item.key)?.status)
        }
    }

    @Test
    fun `user cancellation wakes backoff immediately and respects cancellation`() {
        val control = TransferControl()
        val pool = Executors.newSingleThreadExecutor()
        try {
            val started = System.nanoTime()
            val coordinator = ResumableUploadCoordinator(
                backoff = RetryBackoff(initialDelayMs = 30_000L, maxDelayMs = 60_000L, jitterFraction = 0.0),
                maxActiveWaitMs = 60_000L,
            )
            val future = pool.submit<UploadRunResult> {
                coordinator.run(
                    initialSession = null,
                    connect = { throw ConnectException("Connection refused") },
                    recordStoreFor = { InMemoryUploadRecordStore() },
                    listMedia = { emptyList() },
                    openStream = { ByteArrayInputStream(ByteArray(0)) },
                    control = control,
                )
            }
            Thread.sleep(100)
            control.requestCancel()
            val result = future.get(3, TimeUnit.SECONDS)
            val elapsedMs = (System.nanoTime() - started) / 1_000_000L
            assertEquals(UploadRunOutcome.CANCELLED, result.outcome)
            assertTrue("Expected immediate cancel wakeup, took ${elapsedMs}ms", elapsedMs < 2_500L)
        } finally {
            pool.shutdownNow()
        }
    }

    @Test
    fun `multi file queue recovers mid queue and respects folder exclusion`() {
        val data1 = syntheticBytes(256 * 1024, seed = 1)
        val data2 = syntheticBytes(512 * 1024, seed = 2)
        val data3 = syntheticBytes(128 * 1024, seed = 3)
        val item1 = uploadItem("ext:1", "a.jpg", data1.size.toLong(), albumKey = "ext:DCIM/Camera/")
        val item2 = uploadItem("ext:2", "b.jpg", data2.size.toLong(), albumKey = "ext:DCIM/Camera/")
        val excludedItem = uploadItem("ext:3", "secret.jpg", data3.size.toLong(), albumKey = "ext:DCIM/Excluded/")
        val payloads = mapOf(item1.key to data1, item2.key to data2, excludedItem.key to data3)

        val serverState = SimulatedTransferServerState(destId)
        serverState.beforeChunkPut = { _, job, _ ->
            if (job.name == "b.jpg" && serverState.injectedFailures.getAndIncrement() == 0) {
                MockResponse().setResponseCode(503).setHeader("Content-Type", "application/json")
                    .setBody("""{"title":"Temporary unavailability"}""")
            } else null
        }

        val store = InMemoryUploadRecordStore().apply {
            save(queuedRecord(item1))
            save(queuedRecord(item2))
            save(queuedRecord(excludedItem))
        }
        val cert = newCert()
        newMockServer(cert, serverState).use { server ->
            val coordinator = ResumableUploadCoordinator(
                backoff = RetryBackoff(initialDelayMs = 10L, maxDelayMs = 20L, jitterFraction = 0.0),
                maxActiveWaitMs = 5_000L,
                sleepFn = { _, _, _ -> false },
            )
            val result = coordinator.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { store },
                listMedia = { listOf(item1, item2, excludedItem) },
                openStream = { ByteArrayInputStream(payloads.getValue(it.key)) },
                allowFolder = { it.albumKey != "ext:DCIM/Excluded/" },
            )
            assertEquals("Unexpected outcome (error=${result.errorMessage})", UploadRunOutcome.COMPLETED, result.outcome)
            assertEquals(2, result.completedCount)
            assertEquals(0, result.failedCount)
            assertEquals(BackupStatus.BACKED_UP, store.record(item1.key)?.status)
            assertEquals(BackupStatus.BACKED_UP, store.record(item2.key)?.status)
            assertEquals(BackupStatus.QUEUED, store.record(excludedItem.key)?.status)
            assertEquals(2, serverState.jobsById.size)
        }
    }

    @Test
    fun `checksum mismatch 422 clears stale transfer and succeeds on clean retry`() {
        val payload = syntheticBytes(2 * 1024 * 1024, seed = 7)
        val item = uploadItem("ext:422", "photo.jpg", payload.size.toLong())
        val serverState = SimulatedTransferServerState(destId)
        val completeCalls = AtomicInteger(0)
        serverState.onCompleteOverride = { job ->
            if (completeCalls.getAndIncrement() == 0) {
                MockResponse().setResponseCode(422).setHeader("Content-Type", "application/json")
                    .setBody("""{"title":"SHA-256 mismatch"}""")
            } else null
        }

        val store = InMemoryUploadRecordStore().apply { save(queuedRecord(item)) }
        val cert = newCert()
        newMockServer(cert, serverState).use { server ->
            val coordinator = ResumableUploadCoordinator(
                backoff = RetryBackoff(initialDelayMs = 10L, maxDelayMs = 20L, jitterFraction = 0.0),
                maxActiveWaitMs = 5_000L,
                sleepFn = { _, _, _ -> false },
            )
            val result = coordinator.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { store },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
            )
            assertEquals("Unexpected outcome (error=${result.errorMessage})", UploadRunOutcome.COMPLETED, result.outcome)
            assertEquals(1, result.completedCount)
            assertEquals(2, serverState.createCalls.get())
            assertEquals(1, serverState.cancelCalls.get())
            assertEquals(BackupStatus.BACKED_UP, store.record(item.key)?.status)
        }
    }

    @Test
    fun `repeated 422 marks file failed permanently without looping infinitely`() {
        val payload = syntheticBytes(1024, seed = 9)
        val item = uploadItem("ext:422fail", "corrupt.jpg", payload.size.toLong())
        val serverState = SimulatedTransferServerState(destId)
        serverState.onCompleteOverride = {
            MockResponse().setResponseCode(422).setHeader("Content-Type", "application/json")
                .setBody("""{"title":"SHA-256 mismatch"}""")
        }
        val store = InMemoryUploadRecordStore().apply { save(queuedRecord(item)) }
        val cert = newCert()
        newMockServer(cert, serverState).use { server ->
            val coordinator = ResumableUploadCoordinator(
                backoff = RetryBackoff(initialDelayMs = 10L, maxDelayMs = 20L, jitterFraction = 0.0),
                maxActiveWaitMs = 5_000L,
                maxConsecutive422PerItem = 2,
                sleepFn = { _, _, _ -> false },
            )
            val result = coordinator.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId) },
                recordStoreFor = { store },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
            )
            assertEquals(UploadRunOutcome.FAILED, result.outcome)
            assertEquals(1, result.failedCount)
            assertEquals(2, serverState.createCalls.get())
            assertEquals(BackupStatus.FAILED, store.record(item.key)?.status)
        }
    }

    @Test
    fun `certificate mismatch stops immediately without retrying credentials`() {
        val payload = syntheticBytes(1024, seed = 5)
        val item = uploadItem("ext:sec1", "private.jpg", payload.size.toLong())
        val serverState = SimulatedTransferServerState(destId)
        val store = InMemoryUploadRecordStore().apply { save(queuedRecord(item)) }
        val cert = newCert()
        newMockServer(cert, serverState).use { server ->
            val coordinator = ResumableUploadCoordinator(maxActiveWaitMs = 5_000L)
            val result = coordinator.run(
                initialSession = null,
                connect = { mockSession(server, cert, destId, fingerprintOverride = "0".repeat(64)) },
                recordStoreFor = { store },
                listMedia = { listOf(item) },
                openStream = { ByteArrayInputStream(payload) },
            )
            assertEquals(UploadRunOutcome.FAILED, result.outcome)
            assertEquals(0, server.requestCount)
            assertEquals(BackupStatus.FAILED, store.record(item.key)?.status)
        }
    }

    @Test
    fun `network available signal wakes backoff immediately`() {
        val control = TransferControl()
        val pool = Executors.newSingleThreadExecutor()
        try {
            val started = System.nanoTime()
            val future = pool.submit<Boolean> { control.awaitBackoff(30_000L) }
            Thread.sleep(80)
            control.notifyNetworkAvailable()
            assertTrue(future.get(3, TimeUnit.SECONDS))
            val elapsedMs = (System.nanoTime() - started) / 1_000_000L
            assertTrue("Expected immediate network wakeup, took ${elapsedMs}ms", elapsedMs < 2_500L)
        } finally {
            pool.shutdownNow()
        }
    }

    @Test
    fun `status rollup preserves paused and recovery states and auto backup skips paused`() {
        for (state in listOf(
            BackupStatus.PAUSED,
            BackupStatus.WAITING_FOR_NETWORK,
            BackupStatus.WAITING_FOR_SERVER,
            BackupStatus.RETRYING,
            BackupStatus.VERIFYING,
        )) {
            assertEquals(
                state,
                BackupStatusRollup.resolve(
                    replicas = emptyList(),
                    locationAvailability = mapOf(destId to true),
                    previousStatus = state,
                    hasRemoteId = false,
                    signatureChanged = false,
                    activeDestinationAvailable = true,
                    activeDestinationMarkedMissing = false,
                ),
            )
        }
        val candidates = listOf(
            BackupCandidate("k1", "cam", "Camera", 100, BackupStatus.PAUSED),
            BackupCandidate("k2", "cam", "Camera", 100, BackupStatus.WAITING_FOR_NETWORK),
            BackupCandidate("k3", "cam", "Camera", 100, BackupStatus.NOT_BACKED_UP),
        )
        assertEquals(listOf("k2", "k3"), BackupSelectionPolicy.eligibleForAutomaticBackup(candidates) { true })
        assertEquals(listOf("k1", "k2", "k3"), BackupSelectionPolicy.eligibleForBackupNow(candidates) { true })
    }

    private fun mockSession(
        server: MockWebServer,
        cert: HeldCertificate,
        destinationId: String,
        fingerprintOverride: String? = null,
    ): TransferServerSession {
        val fp = fingerprintOverride ?: fingerprint(cert)
        val url = server.url("/")
        return object : TransferServerSession {
            override val serverId: String = "srv-1"
            override val destinationId: String = destinationId
            override val destinationName: String = "Test Drive"
            override val destinationAvailable: Boolean = true
            override fun openClient(): TransferClient = PocketDriveApi(url, fp, null, token)
        }
    }

    private fun newMockServer(cert: HeldCertificate, state: SimulatedTransferServerState): MockWebServer {
        val key = HandshakeCertificates.Builder().heldCertificate(cert).build()
        return MockWebServer().apply {
            protocols = listOf(okhttp3.Protocol.HTTP_1_1)
            useHttps(key.sslSocketFactory(), false)
            dispatcher = state.dispatcher()
            start()
        }
    }

    private fun newCert(): HeldCertificate = HeldCertificate.Builder().commonName("pocketdrive-test.invalid").build()

    private fun fingerprint(certificate: HeldCertificate): String =
        MessageDigest.getInstance("SHA-256").digest(certificate.certificate.encoded).hexDigest()

    private fun uploadItem(
        key: String,
        name: String,
        size: Long,
        albumKey: String = "ext:DCIM/Camera/",
    ) = UploadItem(
        key = key,
        name = name,
        relativePath = "DCIM/Camera/",
        album = "Camera",
        mime = if (name.endsWith(".mp4")) "video/mp4" else "image/jpeg",
        size = size,
        capturedAt = 1_700_000_000_000L,
        modifiedAt = 1_700_000_000_000L,
        signature = "1:$size:1700000000000:1700000000000",
        albumKey = albumKey,
    )

    private fun queuedRecord(item: UploadItem) = BackupRecord(
        key = item.key,
        signature = item.signature,
        hash = null,
        status = BackupStatus.QUEUED,
        remoteId = null,
        backedAt = 0L,
        verifiedAt = 0L,
        operation = null,
        transfer = null,
        progress = 0L,
        error = null,
        automatic = false,
    )

    private fun syntheticBytes(size: Int, seed: Int = 42): ByteArray {
        val out = ByteArray(size)
        var x = seed
        for (i in 0 until size) {
            x = x * 1103515245 + 12345
            out[i] = ((x ushr 16) and 0xFF).toByte()
        }
        return out
    }

    private fun sha256(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).hexDigest()

    private class InMemoryUploadRecordStore : UploadRecordStore {
        private val rows = ConcurrentHashMap<String, BackupRecord>()
        private val hashes = ConcurrentHashMap<String, String>()
        val verifiedCount = AtomicInteger(0)

        override fun records(): Map<String, BackupRecord> = rows.toMap()
        override fun record(key: String): BackupRecord? = rows[key]
        override fun save(row: BackupRecord) { rows[row.key] = row }
        override fun cachedHash(item: UploadItem): String? = hashes["${item.key}:${item.signature}"]
        override fun saveHash(item: UploadItem, hash: String) { hashes["${item.key}:${item.signature}"] = hash }
        override fun clearHash(item: UploadItem) { hashes.remove("${item.key}:${item.signature}") }
        override fun onUploadVerified(
            session: TransferServerSession,
            item: UploadItem,
            status: com.pocketdrive.mobile.transport.TransferStatus,
            hash: String,
            nowMs: Long,
        ) {
            verifiedCount.incrementAndGet()
        }
    }

    private class SimulatedTransferServerState(private val destinationId: String) {
        class Job(
            val id: String,
            val operationId: String,
            val name: String,
            val size: Long,
            val sha256: String,
            val bytes: ByteArray,
            var receivedBytes: Long = 0L,
            var state: String = "uploading",
        )

        val jobsById = ConcurrentHashMap<String, Job>()
        val jobIdByOperation = ConcurrentHashMap<String, String>()
        val createCalls = AtomicInteger(0)
        val inspectCalls = AtomicInteger(0)
        val cancelCalls = AtomicInteger(0)
        val injectedFailures = AtomicInteger(0)
        val uploadedChunkCounts = ConcurrentHashMap<Long, AtomicInteger>()
        var beforeChunkPut: ((Long, Job, RecordedRequest) -> MockResponse?)? = null
        var afterChunkCommit: ((Long, Job) -> Unit)? = null
        var onCompleteOverride: ((Job) -> MockResponse?)? = null
        private val chunkSize = 4 * 1024 * 1024
        private val lock = Any()

        fun dispatcher(): Dispatcher = object : Dispatcher() {
            override fun dispatch(request: RecordedRequest): MockResponse {
                val path = request.path.orEmpty()
                if (request.method == "POST" && path == "/api/v1/transfers") {
                    createCalls.incrementAndGet()
                    val body = JSONObject(request.body.readUtf8())
                    val size = body.getLong("size")
                    val sha = body.getString("sha256")
                    val media = body.getJSONObject("media")
                    val opId = media.getString("operationId")
                    val name = media.getString("name")
                    synchronized(lock) {
                        val existingId = jobIdByOperation[opId]
                        if (existingId != null) {
                            return jsonStatus(jobsById.getValue(existingId), 201)
                        }
                        val id = opId.ifBlank { UUID.randomUUID().toString() }
                        val job = Job(id, opId, name, size, sha, ByteArray(size.toInt()))
                        jobsById[id] = job
                        jobIdByOperation[opId] = id
                        return jsonStatus(job, 201)
                    }
                }
                val matchChunk = Regex("^/api/v1/transfers/([^/]+)/chunks/(\\d+)$").matchEntire(path)
                if (request.method == "PUT" && matchChunk != null) {
                    val id = matchChunk.groupValues[1]
                    val index = matchChunk.groupValues[2].toLong()
                    val job = synchronized(lock) { jobsById[id] } ?: return MockResponse().setResponseCode(404)
                    beforeChunkPut?.invoke(index, job, request)?.let { return it }
                    val chunkBytes = request.body.readByteArray()
                    synchronized(lock) {
                        if (job.state != "uploading" || index != job.receivedBytes / chunkSize) {
                            return MockResponse().setResponseCode(409)
                        }
                        val expectedCount = minOf(chunkSize.toLong(), job.size - job.receivedBytes).toInt()
                        if (chunkBytes.size != expectedCount) return MockResponse().setResponseCode(400)
                        System.arraycopy(chunkBytes, 0, job.bytes, job.receivedBytes.toInt(), chunkBytes.size)
                        job.receivedBytes += chunkBytes.size
                        uploadedChunkCounts.computeIfAbsent(index) { AtomicInteger(0) }.incrementAndGet()
                    }
                    afterChunkCommit?.invoke(index, job)
                    return jsonStatus(job, 200)
                }
                val matchComplete = Regex("^/api/v1/transfers/([^/]+)/complete$").matchEntire(path)
                if (request.method == "POST" && matchComplete != null) {
                    val id = matchComplete.groupValues[1]
                    val job = synchronized(lock) { jobsById[id] } ?: return MockResponse().setResponseCode(404)
                    onCompleteOverride?.invoke(job)?.let { return it }
                    synchronized(lock) {
                        if (job.state == "complete") return jsonStatus(job, 200)
                        if (job.receivedBytes != job.size) return MockResponse().setResponseCode(409)
                        val actual = MessageDigest.getInstance("SHA-256").digest(job.bytes).hexDigest()
                        if (actual != job.sha256) return MockResponse().setResponseCode(422)
                        job.state = "complete"
                        return jsonStatus(job, 200)
                    }
                }
                val matchCancel = Regex("^/api/v1/transfers/([^/]+)/cancel$").matchEntire(path)
                if (request.method == "POST" && matchCancel != null) {
                    cancelCalls.incrementAndGet()
                    val id = matchCancel.groupValues[1]
                    val job = synchronized(lock) { jobsById[id] } ?: return MockResponse().setResponseCode(404)
                    synchronized(lock) {
                        if (job.state == "complete") return MockResponse().setResponseCode(409)
                        job.state = "canceled"
                        return jsonStatus(job, 200)
                    }
                }
                val matchGet = Regex("^/api/v1/transfers/([^/]+)$").matchEntire(path)
                if (request.method == "GET" && matchGet != null) {
                    inspectCalls.incrementAndGet()
                    val id = matchGet.groupValues[1]
                    val job = synchronized(lock) { jobsById[id] } ?: return MockResponse().setResponseCode(404)
                    return jsonStatus(job, 200)
                }
                return MockResponse().setResponseCode(404)
            }
        }

        private fun jsonStatus(job: Job, code: Int): MockResponse = MockResponse()
            .setResponseCode(code)
            .setHeader("Content-Type", "application/json")
            .setBody(
                JSONObject()
                    .put("id", job.id)
                    .put("size", job.size)
                    .put("sha256", job.sha256)
                    .put("chunkSize", chunkSize)
                    .put("receivedBytes", job.receivedBytes)
                    .put("state", job.state)
                    .put("destinationId", destinationId)
                    .toString(),
            )
    }
}
