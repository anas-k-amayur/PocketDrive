package com.pocketdrive.mobile.backup

import com.pocketdrive.mobile.transport.ApiFailure
import com.pocketdrive.mobile.transport.TransferStatus
import com.pocketdrive.mobile.transport.hexDigest
import org.json.JSONObject
import java.io.Closeable
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.security.MessageDigest
import java.util.UUID

data class UploadItem(
    val key: String,
    val name: String,
    val relativePath: String,
    val album: String,
    val mime: String,
    val size: Long,
    val capturedAt: Long,
    val modifiedAt: Long,
    val signature: String,
    val albumKey: String,
)

interface TransferClient : Closeable {
    fun inspect(id: String): TransferStatus
    fun create(size: Long, sha256: String, media: JSONObject): TransferStatus
    fun upload(id: String, index: Long, bytes: ByteArray, count: Int): TransferStatus
    fun complete(id: String): TransferStatus
    fun cancel(id: String): TransferStatus
}

interface TransferServerSession {
    val serverId: String
    val destinationId: String
    val destinationName: String
    val destinationAvailable: Boolean
    fun openClient(): TransferClient
    fun refreshAvailability(): Boolean = destinationAvailable
}

interface UploadRecordStore {
    fun records(): Map<String, BackupRecord>
    fun record(key: String): BackupRecord? = records()[key]
    fun save(row: BackupRecord)
    fun cachedHash(item: UploadItem): String?
    fun saveHash(item: UploadItem, hash: String)
    fun clearHash(item: UploadItem)
    fun onUploadVerified(session: TransferServerSession, item: UploadItem, status: TransferStatus, hash: String, nowMs: Long)
}

enum class UploadRunOutcome {
    COMPLETED,
    PAUSED,
    CANCELLED,
    HANDOFF_TO_BACKGROUND,
    FAILED,
}

data class UploadRunResult(
    val outcome: UploadRunOutcome,
    val completedCount: Int,
    val failedCount: Int,
    val remainingCount: Int,
    val errorMessage: String? = null,
)

class ResumableUploadCoordinator(
    private val backoff: RetryBackoff = RetryBackoff(),
    private val maxActiveWaitMs: Long = 5 * 60_000L,
    private val maxConsecutive422PerItem: Int = 2,
    private val clockMs: () -> Long = System::currentTimeMillis,
    private val nanoClock: () -> Long = System::nanoTime,
    private val sleepFn: (TransferControl, Long, () -> Boolean) -> Boolean = { control, delay, stop ->
        control.awaitBackoff(delay, stop)
    },
    private val isNetworkAvailable: () -> Boolean = { true },
) {
    private class InterruptedUpload(val reason: InterruptReason) : IOException()

    fun run(
        initialSession: TransferServerSession?,
        connect: () -> TransferServerSession,
        recordStoreFor: (TransferServerSession) -> UploadRecordStore,
        listMedia: () -> List<UploadItem>,
        openStream: (UploadItem) -> InputStream,
        validateItemStillMatches: (UploadItem) -> Boolean = { true },
        allowAutomatic: (UploadItem) -> Boolean = { true },
        allowFolder: (UploadItem) -> Boolean = { true },
        scopeFilter: (UploadItem) -> Boolean = { true },
        scopeLabel: String? = null,
        control: TransferControl = TransferControl(),
        externalStop: () -> Boolean = { false },
        onSnapshot: (TransferSnapshot) -> Unit = {},
        onRecordUpdated: (BackupRecord) -> Unit = {},
        onReconcileOnReconnect: ((TransferServerSession, List<UploadItem>) -> Unit)? = null,
    ): UploadRunResult {
        var session = initialSession
        var reconciledThisSession = initialSession != null
        var retryAttempt = 0
        var waitingSinceMs: Long? = null
        val checksumRetries = mutableMapOf<String, Int>()
        val completedKeys = linkedSetOf<String>()
        val failedKeys = linkedSetOf<String>()
        var lastError: String? = null
        var knownTotalFiles = 0

        fun emit(
            phase: TransferSessionPhase,
            totalFiles: Int = knownTotalFiles,
            completedFiles: Int = completedKeys.size,
            fileName: String? = null,
            bytes: Long = 0L,
            fileSize: Long = 0L,
            speed: Long = 0L,
            statusText: String? = null,
            error: String? = null,
            attempt: Int = 0,
            delayMs: Long = 0L,
        ) {
            onSnapshot(
                TransferSnapshot(
                    phase = phase,
                    completedFiles = completedFiles,
                    totalFiles = totalFiles,
                    currentFileName = fileName,
                    currentBytes = bytes,
                    currentFileSize = fileSize,
                    bytesPerSecond = speed,
                    scopeLabel = scopeLabel,
                    statusText = statusText,
                    errorMessage = error,
                    retryAttempt = attempt,
                    nextRetryDelayMs = delayMs,
                    updatedAtMs = clockMs(),
                ),
            )
        }

        fun currentStopReason(item: UploadItem? = null, isAutomatic: Boolean = false): InterruptReason {
            return when {
                control.isCancelRequested -> InterruptReason.CANCEL
                control.isPauseRequested -> InterruptReason.PAUSE
                control.isTimeoutRequested -> InterruptReason.TIMEOUT
                externalStop() -> InterruptReason.WORKER_STOPPED
                item != null && !allowFolder(item) -> InterruptReason.FOLDER_EXCLUDED
                item != null && isAutomatic && !allowAutomatic(item) -> InterruptReason.CHARGING_REQUIRED
                else -> InterruptReason.NONE
            }
        }

        fun waitForRetry(
            phase: TransferSessionPhase,
            fileName: String?,
            errorMessage: String?,
            bytes: Long = 0L,
            fileSize: Long = 0L,
            totalFiles: Int = knownTotalFiles,
        ): UploadRunOutcome? {
            if (control.isCancelRequested) return UploadRunOutcome.CANCELLED
            if (control.isPauseRequested) return UploadRunOutcome.PAUSED
            if (control.isTimeoutRequested || externalStop()) return UploadRunOutcome.HANDOFF_TO_BACKGROUND

            val now = clockMs()
            val startWait = waitingSinceMs ?: now.also { waitingSinceMs = it }
            val elapsedWait = now - startWait
            if (maxActiveWaitMs in 0..elapsedWait) {
                return UploadRunOutcome.HANDOFF_TO_BACKGROUND
            }

            retryAttempt += 1
            val rawDelay = backoff.delayForAttempt(retryAttempt)
            val remainingWindow = (maxActiveWaitMs - elapsedWait).coerceAtLeast(1L)
            val delay = minOf(rawDelay, remainingWindow)
            val text = when (phase) {
                TransferSessionPhase.WAITING_FOR_NETWORK -> "Waiting for Wi-Fi connection"
                TransferSessionPhase.WAITING_FOR_SERVER -> "Waiting for Windows PC"
                else -> "Connection interrupted · retrying"
            }
            emit(
                phase = phase,
                totalFiles = totalFiles,
                completedFiles = completedKeys.size,
                fileName = fileName,
                bytes = bytes,
                fileSize = fileSize,
                statusText = text,
                error = errorMessage,
                attempt = retryAttempt,
                delayMs = delay,
            )
            val woken = sleepFn(control, delay) { externalStop() }
            if (woken) {
                return when {
                    control.isCancelRequested -> UploadRunOutcome.CANCELLED
                    control.isPauseRequested -> UploadRunOutcome.PAUSED
                    control.isTimeoutRequested || externalStop() -> UploadRunOutcome.HANDOFF_TO_BACKGROUND
                    else -> null // Network became available: retry immediately!
                }
            }
            return null
        }

        fun finishWithStop(outcome: UploadRunOutcome, remaining: Int, message: String? = null): UploadRunResult {
            val phase = when (outcome) {
                UploadRunOutcome.COMPLETED -> TransferSessionPhase.COMPLETED
                UploadRunOutcome.PAUSED -> TransferSessionPhase.PAUSED
                UploadRunOutcome.CANCELLED -> TransferSessionPhase.CANCELLED
                UploadRunOutcome.HANDOFF_TO_BACKGROUND -> {
                    if (!isNetworkAvailable()) TransferSessionPhase.WAITING_FOR_NETWORK
                    else TransferSessionPhase.WAITING_FOR_SERVER
                }
                UploadRunOutcome.FAILED -> TransferSessionPhase.FAILED
            }
            val statusText = when (outcome) {
                UploadRunOutcome.COMPLETED -> if (completedKeys.isEmpty() && failedKeys.isEmpty()) "All files up to date" else "Backup complete"
                UploadRunOutcome.PAUSED -> "Backup paused"
                UploadRunOutcome.CANCELLED -> "Backup canceled"
                UploadRunOutcome.HANDOFF_TO_BACKGROUND -> {
                    if (!isNetworkAvailable()) "Waiting for Wi-Fi · will resume automatically"
                    else "Waiting for Windows PC · will resume automatically"
                }
                UploadRunOutcome.FAILED -> message ?: "Backup failed"
            }
            emit(
                phase = phase,
                totalFiles = knownTotalFiles,
                completedFiles = completedKeys.size,
                statusText = statusText,
                error = message,
            )
            return UploadRunResult(outcome, completedKeys.size, failedKeys.size, remaining, message)
        }

        while (true) {
            val preStop = currentStopReason()
            when (preStop) {
                InterruptReason.CANCEL -> return finishWithStop(UploadRunOutcome.CANCELLED, 0)
                InterruptReason.PAUSE -> return finishWithStop(UploadRunOutcome.PAUSED, 0)
                InterruptReason.TIMEOUT, InterruptReason.WORKER_STOPPED -> {
                    return finishWithStop(UploadRunOutcome.HANDOFF_TO_BACKGROUND, 0)
                }
                else -> Unit
            }

            if (session == null || !reconciledThisSession) {
                control.clearNetworkWake()
                if (!isNetworkAvailable()) {
                    val waitOutcome = waitForRetry(
                        phase = TransferSessionPhase.WAITING_FOR_NETWORK,
                        fileName = null,
                        errorMessage = "Waiting for Wi-Fi or local network.",
                    )
                    if (waitOutcome != null) return finishWithStop(waitOutcome, knownTotalFiles - completedKeys.size, lastError)
                    continue
                }
                val connected = try {
                    connect()
                } catch (error: Exception) {
                    val kind = TransferFailureClassifier.classify(error)
                    lastError = error.message?.take(160) ?: "Windows PC is unreachable."
                    if (kind == FailureKind.SECURITY_OR_AUTH || kind == FailureKind.PERMANENT) {
                        return finishWithStop(UploadRunOutcome.FAILED, knownTotalFiles - completedKeys.size, lastError)
                    }
                    val phase = if (!isNetworkAvailable()) TransferSessionPhase.WAITING_FOR_NETWORK else TransferSessionPhase.WAITING_FOR_SERVER
                    val waitOutcome = waitForRetry(phase, null, lastError)
                    if (waitOutcome != null) return finishWithStop(waitOutcome, knownTotalFiles - completedKeys.size, lastError)
                    continue
                }
                session = connected
                reconciledThisSession = true
                if (onReconcileOnReconnect != null) {
                    try {
                        onReconcileOnReconnect(connected, listMedia())
                    } catch (error: Exception) {
                        val kind = TransferFailureClassifier.classify(error)
                        lastError = error.message?.take(160) ?: "Could not sync with Windows PC."
                        if (kind == FailureKind.SECURITY_OR_AUTH || kind == FailureKind.PERMANENT) {
                            return finishWithStop(UploadRunOutcome.FAILED, knownTotalFiles - completedKeys.size, lastError)
                        }
                        session = null
                        reconciledThisSession = false
                        val phase = if (!isNetworkAvailable()) TransferSessionPhase.WAITING_FOR_NETWORK else TransferSessionPhase.WAITING_FOR_SERVER
                        val waitOutcome = waitForRetry(phase, null, lastError)
                        if (waitOutcome != null) return finishWithStop(waitOutcome, knownTotalFiles - completedKeys.size, lastError)
                        continue
                    }
                }
            }

            val activeSession = session!!
            if (!activeSession.destinationAvailable) {
                lastError = "Backup destination unavailable."
                session = null
                reconciledThisSession = false
                val waitOutcome = waitForRetry(TransferSessionPhase.WAITING_FOR_SERVER, null, lastError)
                if (waitOutcome != null) return finishWithStop(waitOutcome, knownTotalFiles - completedKeys.size, lastError)
                continue
            }

            val recordStore = recordStoreFor(activeSession)
            val media = listMedia()
            val recordsSnapshot = recordStore.records()
            val pending = media.filter { item ->
                val rec = recordsSnapshot[item.key] ?: return@filter false
                rec.status in BackupStatus.PENDING_QUEUE_STATES &&
                    scopeFilter(item) &&
                    allowFolder(item) &&
                    (!rec.automatic || allowAutomatic(item))
            }
            if (pending.isEmpty()) {
                val outcome = if (failedKeys.isNotEmpty() && completedKeys.isEmpty()) UploadRunOutcome.FAILED else UploadRunOutcome.COMPLETED
                return finishWithStop(outcome, 0, lastError)
            }

            knownTotalFiles = maxOf(knownTotalFiles, completedKeys.size + pending.size)
            var shouldReconnect = false
            var retryPhase = TransferSessionPhase.RETRYING
            var retryFileName: String? = null
            var retryBytes = 0L
            var retryFileSize = 0L
            var stopOutcome: UploadRunOutcome? = null

            activeSession.openClient().use { client ->
                for (item in pending) {
                    var row = recordStore.record(item.key) ?: continue
                    if (row.status !in BackupStatus.PENDING_QUEUE_STATES) continue
                    val isAutomatic = row.automatic
                    val stopBefore = currentStopReason(item, isAutomatic)
                    if (stopBefore != InterruptReason.NONE) {
                        when (stopBefore) {
                            InterruptReason.CANCEL -> { stopOutcome = UploadRunOutcome.CANCELLED; break }
                            InterruptReason.PAUSE -> {
                                row = row.copy(status = BackupStatus.PAUSED)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                stopOutcome = UploadRunOutcome.PAUSED
                                break
                            }
                            InterruptReason.TIMEOUT, InterruptReason.WORKER_STOPPED -> {
                                row = row.copy(status = BackupStatus.QUEUED)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                stopOutcome = UploadRunOutcome.HANDOFF_TO_BACKGROUND
                                break
                            }
                            InterruptReason.FOLDER_EXCLUDED, InterruptReason.CHARGING_REQUIRED -> {
                                continue
                            }
                            InterruptReason.NONE -> Unit
                        }
                    }

                    if (row.signature != item.signature) {
                        row = BackupRecord(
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
                            automatic = isAutomatic,
                        )
                        recordStore.save(row)
                        onRecordUpdated(row)
                    }

                    val checkInterrupted = {
                        val reason = currentStopReason(item, isAutomatic)
                        if (reason != InterruptReason.NONE) throw InterruptedUpload(reason)
                    }

                    try {
                        val hash = row.hash ?: recordStore.cachedHash(item) ?: computeDigest(item, openStream, validateItemStillMatches, checkInterrupted)
                            .also { recordStore.saveHash(item, it) }
                        val operation = row.operation ?: UUID.randomUUID().toString()
                        row = row.copy(hash = hash, status = BackupStatus.BACKING_UP, operation = operation, error = null)
                        recordStore.save(row)
                        onRecordUpdated(row)

                        emit(
                            phase = TransferSessionPhase.UPLOADING,
                            totalFiles = knownTotalFiles,
                            completedFiles = completedKeys.size,
                            fileName = item.name,
                            bytes = row.progress,
                            fileSize = item.size,
                            statusText = "Preparing upload",
                        )

                        checkInterrupted()
                        val meta = JSONObject()
                            .put("key", item.key)
                            .put("name", item.name)
                            .put("relativePath", item.relativePath)
                            .put("album", item.album)
                            .put("mimeType", item.mime)
                            .put("capturedAt", item.capturedAt)
                            .put("modifiedAt", item.modifiedAt)
                            .put("destinationId", activeSession.destinationId)
                            .put("operationId", operation)

                        val status = resolveOrCreateTransfer(client, activeSession.destinationId, item, hash, row.transfer, meta)
                        if (status.state == "canceled") {
                            throw IOException("Unexpected Windows transfer state: transfer was canceled.")
                        }
                        if (status.size != item.size || status.sha256 != hash || status.state !in setOf("uploading", "complete")) {
                            throw IOException("Unexpected Windows transfer state.")
                        }
                        if (status.destinationId != null && status.destinationId != activeSession.destinationId) {
                            throw ApiFailure(409)
                        }

                        row = row.copy(transfer = status.id, progress = status.receivedBytes, status = BackupStatus.BACKING_UP)
                        recordStore.save(row)
                        onRecordUpdated(row)

                        // Successfully reached the server and verified offset -> reset backoff!
                        retryAttempt = 0
                        waitingSinceMs = null
                        control.clearNetworkWake()

                        if (status.state != "complete") {
                            val startNanos = nanoClock()
                            emit(
                                phase = TransferSessionPhase.UPLOADING,
                                totalFiles = knownTotalFiles,
                                completedFiles = completedKeys.size,
                                fileName = item.name,
                                bytes = row.progress,
                                fileSize = item.size,
                                speed = 0L,
                                statusText = if (row.progress > 0L) "Resuming upload" else "Uploading",
                            )
                            val buffer = ByteArray(status.chunkSize)
                            openStream(item).use { source ->
                                skipBytes(source, status.receivedBytes, buffer, checkInterrupted)
                                while (row.progress < item.size) {
                                    checkInterrupted()
                                    val count = minOf(buffer.size.toLong(), item.size - row.progress).toInt()
                                    readFully(source, buffer, count)
                                    val response = client.upload(status.id, row.progress / status.chunkSize, buffer, count)
                                    val offset = row.progress + count
                                    if (response.receivedBytes != offset || response.id != status.id || response.sha256 != hash) {
                                        throw IOException("Windows returned an invalid upload offset.")
                                    }
                                    row = row.copy(progress = offset)
                                    recordStore.save(row)
                                    onRecordUpdated(row)
                                    val elapsedSec = maxOf(0.001, (nanoClock() - startNanos) / 1_000_000_000.0)
                                    val speed = ((offset - status.receivedBytes) / elapsedSec).toLong().coerceAtLeast(0L)
                                    emit(
                                        phase = TransferSessionPhase.UPLOADING,
                                        totalFiles = knownTotalFiles,
                                        completedFiles = completedKeys.size,
                                        fileName = item.name,
                                        bytes = offset,
                                        fileSize = item.size,
                                        speed = speed,
                                        statusText = "Uploading",
                                    )
                                }
                                if (source.read() != -1) {
                                    throw IOException("This file changed during backup.")
                                }
                            }
                            checkInterrupted()
                        }

                        row = row.copy(status = BackupStatus.VERIFYING)
                        recordStore.save(row)
                        onRecordUpdated(row)
                        emit(
                            phase = TransferSessionPhase.VERIFYING,
                            totalFiles = knownTotalFiles,
                            completedFiles = completedKeys.size,
                            fileName = item.name,
                            bytes = item.size,
                            fileSize = item.size,
                            statusText = "Verifying SHA-256",
                        )

                        val complete = if (status.state == "complete") status else client.complete(status.id)
                        if (complete.id != status.id || complete.sha256 != hash || complete.size != item.size || complete.state != "complete") {
                            throw IOException("Windows could not confirm the completed backup.")
                        }

                        val now = clockMs()
                        row = row.copy(
                            status = BackupStatus.BACKED_UP,
                            remoteId = complete.id,
                            backedAt = now,
                            verifiedAt = now,
                            transfer = null,
                            operation = null,
                            progress = item.size,
                            error = null,
                        )
                        recordStore.save(row)
                        recordStore.onUploadVerified(activeSession, item, complete, hash, now)
                        checksumRetries.remove(item.key)
                        completedKeys.add(item.key)
                        onRecordUpdated(row)
                        emit(
                            phase = TransferSessionPhase.UPLOADING,
                            totalFiles = knownTotalFiles,
                            completedFiles = completedKeys.size,
                            fileName = item.name,
                            bytes = item.size,
                            fileSize = item.size,
                            statusText = "Verified",
                        )
                    } catch (interrupted: InterruptedUpload) {
                        when (interrupted.reason) {
                            InterruptReason.CANCEL -> {
                                stopOutcome = UploadRunOutcome.CANCELLED
                                break
                            }
                            InterruptReason.PAUSE -> {
                                row = row.copy(status = BackupStatus.PAUSED)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                stopOutcome = UploadRunOutcome.PAUSED
                                break
                            }
                            InterruptReason.TIMEOUT, InterruptReason.WORKER_STOPPED -> {
                                row = row.copy(status = BackupStatus.QUEUED)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                stopOutcome = UploadRunOutcome.HANDOFF_TO_BACKGROUND
                                break
                            }
                            InterruptReason.FOLDER_EXCLUDED, InterruptReason.CHARGING_REQUIRED -> {
                                row = row.copy(status = BackupStatus.QUEUED)
                                recordStore.save(row)
                                onRecordUpdated(row)
                            }
                            InterruptReason.NONE -> Unit
                        }
                    } catch (error: Exception) {
                        val kind = TransferFailureClassifier.classify(error)
                        lastError = error.message?.take(160) ?: "Backup failed."
                        when (kind) {
                            FailureKind.CHECKSUM_MISMATCH -> {
                                runCatching { row.transfer?.let { client.cancel(it) } }
                                recordStore.clearHash(item)
                                val attempts = (checksumRetries[item.key] ?: 0) + 1
                                checksumRetries[item.key] = attempts
                                row = row.copy(
                                    hash = null,
                                    operation = null,
                                    transfer = null,
                                    progress = 0L,
                                    status = if (attempts < maxConsecutive422PerItem) BackupStatus.RETRYING else BackupStatus.FAILED,
                                    error = lastError,
                                )
                                recordStore.save(row)
                                onRecordUpdated(row)
                                if (attempts < maxConsecutive422PerItem) {
                                    retryPhase = TransferSessionPhase.RETRYING
                                    retryFileName = item.name
                                    retryBytes = 0L
                                    retryFileSize = item.size
                                    shouldReconnect = true
                                    break
                                } else {
                                    failedKeys.add(item.key)
                                }
                            }

                            FailureKind.DESTINATION_CONFLICT -> {
                                // Check whether the transfer offset simply advanced or the active destination changed.
                                val recoveredStatus = row.transfer?.let { transferId ->
                                    runCatching { client.inspect(transferId) }.getOrNull()
                                }
                                if (recoveredStatus != null &&
                                    recoveredStatus.state in setOf("uploading", "complete") &&
                                    (recoveredStatus.destinationId == null || recoveredStatus.destinationId == activeSession.destinationId)
                                ) {
                                    row = row.copy(
                                        progress = recoveredStatus.receivedBytes,
                                        status = BackupStatus.RETRYING,
                                        error = lastError,
                                    )
                                    recordStore.save(row)
                                    onRecordUpdated(row)
                                    retryPhase = TransferSessionPhase.RETRYING
                                    retryFileName = item.name
                                    retryBytes = row.progress
                                    retryFileSize = item.size
                                    shouldReconnect = true
                                    break
                                }
                                // Preserve operation/transfer/progress so switching back to the destination can resume.
                                row = row.copy(status = BackupStatus.WAITING_FOR_SERVER, error = lastError)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                retryPhase = TransferSessionPhase.WAITING_FOR_SERVER
                                retryFileName = item.name
                                retryBytes = row.progress
                                retryFileSize = item.size
                                shouldReconnect = true
                                break
                            }

                            FailureKind.RETRYABLE_NETWORK -> {
                                val nextStatus = if (!isNetworkAvailable()) BackupStatus.WAITING_FOR_NETWORK else BackupStatus.RETRYING
                                row = row.copy(status = nextStatus, error = lastError)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                retryPhase = if (nextStatus == BackupStatus.WAITING_FOR_NETWORK) {
                                    TransferSessionPhase.WAITING_FOR_NETWORK
                                } else {
                                    TransferSessionPhase.RETRYING
                                }
                                retryFileName = item.name
                                retryBytes = row.progress
                                retryFileSize = item.size
                                shouldReconnect = true
                                break
                            }

                            FailureKind.RETRYABLE_SERVER -> {
                                val serverWait = error is ApiFailure && error.status in setOf(503, 507)
                                val nextStatus = if (serverWait) BackupStatus.WAITING_FOR_SERVER else BackupStatus.RETRYING
                                row = row.copy(status = nextStatus, error = lastError)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                retryPhase = if (serverWait) {
                                    TransferSessionPhase.WAITING_FOR_SERVER
                                } else {
                                    TransferSessionPhase.RETRYING
                                }
                                retryFileName = item.name
                                retryBytes = row.progress
                                retryFileSize = item.size
                                shouldReconnect = true
                                break
                            }

                            FailureKind.SECURITY_OR_AUTH -> {
                                row = row.copy(status = BackupStatus.FAILED, error = lastError)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                failedKeys.add(item.key)
                                stopOutcome = UploadRunOutcome.FAILED
                                break
                            }

                            FailureKind.PERMANENT -> {
                                row = row.copy(status = BackupStatus.FAILED, error = lastError)
                                recordStore.save(row)
                                onRecordUpdated(row)
                                failedKeys.add(item.key)
                            }
                        }
                    }
                }
            }

            if (stopOutcome != null) {
                val remaining = countRemaining(recordStore, listMedia(), scopeFilter, allowFolder, allowAutomatic)
                return finishWithStop(stopOutcome!!, remaining, lastError)
            }

            if (shouldReconnect) {
                session = null
                reconciledThisSession = false
                val waitOutcome = waitForRetry(
                    phase = retryPhase,
                    fileName = retryFileName,
                    errorMessage = lastError,
                    bytes = retryBytes,
                    fileSize = retryFileSize,
                    totalFiles = knownTotalFiles,
                )
                if (waitOutcome != null) {
                    val remaining = countRemaining(recordStore, listMedia(), scopeFilter, allowFolder, allowAutomatic)
                    return finishWithStop(waitOutcome, remaining, lastError)
                }
                continue
            }

            // Re-scan records in case more items were queued during this run.
            val stillPending = countRemaining(recordStore, listMedia(), scopeFilter, allowFolder, allowAutomatic)
            if (stillPending == 0) {
                val outcome = if (failedKeys.isNotEmpty() && completedKeys.isEmpty()) UploadRunOutcome.FAILED else UploadRunOutcome.COMPLETED
                return finishWithStop(outcome, 0, lastError)
            }
        }
    }

    private fun resolveOrCreateTransfer(
        client: TransferClient,
        destinationId: String,
        item: UploadItem,
        hash: String,
        existingTransferId: String?,
        meta: JSONObject,
    ): TransferStatus {
        if (!existingTransferId.isNullOrBlank()) {
            try {
                val inspected = client.inspect(existingTransferId)
                if (inspected.size == item.size && inspected.sha256 == hash &&
                    (inspected.destinationId == null || inspected.destinationId == destinationId)
                ) {
                    return inspected
                }
            } catch (error: ApiFailure) {
                if (error.status != 404) throw error
                // Transfer ID was purged or not yet created on server; recover/create via persistent operationId.
            }
        }
        return client.create(item.size, hash, meta)
    }

    private fun countRemaining(
        recordStore: UploadRecordStore,
        media: List<UploadItem>,
        scopeFilter: (UploadItem) -> Boolean,
        allowFolder: (UploadItem) -> Boolean,
        allowAutomatic: (UploadItem) -> Boolean,
    ): Int {
        val records = recordStore.records()
        return media.count { item ->
            val rec = records[item.key] ?: return@count false
            rec.status in BackupStatus.PENDING_QUEUE_STATES &&
                scopeFilter(item) &&
                allowFolder(item) &&
                (!rec.automatic || allowAutomatic(item))
        }
    }

    private fun computeDigest(
        item: UploadItem,
        openStream: (UploadItem) -> InputStream,
        validateItemStillMatches: (UploadItem) -> Boolean,
        checkInterrupted: () -> Unit,
    ): String {
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(128 * 1024)
        var size = 0L
        openStream(item).use { source ->
            while (true) {
                checkInterrupted()
                val count = source.read(buffer)
                if (count < 0) break
                digest.update(buffer, 0, count)
                size += count
            }
        }
        if (size != item.size || !validateItemStillMatches(item)) {
            throw IOException("This file changed or became unavailable during backup.")
        }
        return digest.digest().hexDigest()
    }

    private fun skipBytes(
        source: InputStream,
        count: Long,
        buffer: ByteArray,
        checkInterrupted: () -> Unit,
    ) {
        var remaining = count
        while (remaining > 0L) {
            checkInterrupted()
            val skipped = source.skip(remaining)
            if (skipped > 0L) {
                remaining -= skipped
            } else {
                val length = minOf(remaining, buffer.size.toLong()).toInt()
                readFully(source, buffer, length)
                remaining -= length
            }
        }
    }

    private fun readFully(source: InputStream, buffer: ByteArray, length: Int) {
        var written = 0
        while (written < length) {
            val count = source.read(buffer, written, length - written)
            if (count < 0) throw IOException("This file changed during backup.")
            written += count
        }
    }
}
