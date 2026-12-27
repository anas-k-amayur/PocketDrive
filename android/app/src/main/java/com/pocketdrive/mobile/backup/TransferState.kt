package com.pocketdrive.mobile.backup

import com.pocketdrive.mobile.transport.ApiFailure
import java.io.EOFException
import java.io.IOException
import java.io.InterruptedIOException
import java.net.SocketException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.cert.CertificateException
import java.util.concurrent.CopyOnWriteArraySet
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLException
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLPeerUnverifiedException
import kotlin.math.pow

object BackupStatus {
    const val NOT_BACKED_UP = "not_backed_up"
    const val BACKED_UP = "backed_up"
    const val BACKED_UP_OFFLINE = "backed_up_offline"
    const val MISSING_ON_DESTINATION = "missing_on_destination"
    const val MODIFIED = "modified"
    const val QUEUED = "queued"
    const val BACKING_UP = "backing_up"
    const val VERIFYING = "verifying"
    const val WAITING_FOR_NETWORK = "waiting_for_network"
    const val WAITING_FOR_SERVER = "waiting_for_server"
    const val RETRYING = "retrying"
    const val PAUSED = "paused"
    const val FAILED = "failed"
    const val CANCELED = "canceled"

    val ACTIVE_UPLOAD_STATES = setOf(QUEUED, BACKING_UP, VERIFYING, WAITING_FOR_NETWORK, WAITING_FOR_SERVER, RETRYING)
    val PENDING_QUEUE_STATES = ACTIVE_UPLOAD_STATES + PAUSED
    val PRESERVED_DURING_RECONCILE = PENDING_QUEUE_STATES + FAILED
    val IN_FLIGHT_DISPLAY_STATES = setOf(BACKING_UP, VERIFYING, RETRYING)
    val DONE_STATES = setOf(BACKED_UP, BACKED_UP_OFFLINE)
}

enum class TransferSessionPhase {
    IDLE,
    UPLOADING,
    VERIFYING,
    WAITING_FOR_NETWORK,
    WAITING_FOR_SERVER,
    RETRYING,
    PAUSED,
    COMPLETED,
    FAILED,
    CANCELLED,
}

data class TransferSnapshot(
    val phase: TransferSessionPhase = TransferSessionPhase.IDLE,
    val completedFiles: Int = 0,
    val totalFiles: Int = 0,
    val currentFileName: String? = null,
    val currentBytes: Long = 0L,
    val currentFileSize: Long = 0L,
    val bytesPerSecond: Long = 0L,
    val scopeLabel: String? = null,
    val statusText: String? = null,
    val errorMessage: String? = null,
    val retryAttempt: Int = 0,
    val nextRetryDelayMs: Long = 0L,
    val updatedAtMs: Long = System.currentTimeMillis(),
) {
    val isRunning: Boolean
        get() = phase in setOf(
            TransferSessionPhase.UPLOADING,
            TransferSessionPhase.VERIFYING,
            TransferSessionPhase.WAITING_FOR_NETWORK,
            TransferSessionPhase.WAITING_FOR_SERVER,
            TransferSessionPhase.RETRYING,
        )

    val isWaiting: Boolean
        get() = phase in setOf(
            TransferSessionPhase.WAITING_FOR_NETWORK,
            TransferSessionPhase.WAITING_FOR_SERVER,
            TransferSessionPhase.RETRYING,
        )

    fun progressPercent(): Int {
        if (totalFiles <= 0) return 0
        val fileFraction = if (currentFileSize > 0L) {
            (currentBytes.toDouble() / currentFileSize.toDouble()).coerceIn(0.0, 1.0)
        } else {
            0.0
        }
        val overall = ((completedFiles + fileFraction) / totalFiles.toDouble()).coerceIn(0.0, 1.0)
        return (overall * 1000.0).toInt()
    }
}

enum class FailureKind {
    RETRYABLE_NETWORK,
    RETRYABLE_SERVER,
    DESTINATION_CONFLICT,
    CHECKSUM_MISMATCH,
    SECURITY_OR_AUTH,
    PERMANENT,
}

object TransferFailureClassifier {
    private val securityHints = listOf(
        "certificate",
        "identity",
        "pinning",
        "protocol changed",
        "untrusted",
        "refused access",
        "pkix",
        "trust anchor",
        "verify failed",
        "chain validation",
    )
    private val transportHints = listOf(
        "unexpected end of stream",
        "connection reset",
        "connection abort",
        "connection closed by peer",
        "terminated the handshake",
        "handshake aborted",
        "software caused connection abort",
        "broken pipe",
        "network is unreachable",
        "host is unreachable",
        "failed to connect",
        "connection refused",
        "stream was reset",
        "timed out",
        "route to host",
        "windows is unreachable",
        "socket closed",
        "econnreset",
        "epipe",
        "enetunreach",
        "ehostunreach",
        "etimedout",
        "eof",
    )
    private val permanentIoHints = listOf(
        "this file changed",
        "allow access to media location metadata",
        "this media is unavailable",
        "invalid transfer state",
        "unexpected windows transfer state",
        "could not confirm the completed backup",
        "invalid upload offset",
        "scan the qr code",
    )

    fun classify(error: Throwable): FailureKind {
        return when (error) {
            is SecurityException,
            is CertificateException,
            is SSLPeerUnverifiedException,
            -> FailureKind.SECURITY_OR_AUTH

            is ApiFailure -> when (error.status) {
                401, 403 -> FailureKind.SECURITY_OR_AUTH
                408, 429, 502, 503, 504, 507 -> FailureKind.RETRYABLE_SERVER
                409 -> FailureKind.DESTINATION_CONFLICT
                422 -> FailureKind.CHECKSUM_MISMATCH
                else -> FailureKind.PERMANENT
            }

            is SSLHandshakeException -> {
                val cause = error.cause
                val msg = error.message.orEmpty().lowercase()
                when {
                    cause is CertificateException || cause is SSLPeerUnverifiedException -> FailureKind.SECURITY_OR_AUTH
                    securityHints.any { it in msg } -> FailureKind.SECURITY_OR_AUTH
                    cause is EOFException || cause is SocketException || cause is SocketTimeoutException -> FailureKind.RETRYABLE_NETWORK
                    transportHints.any { it in msg } || "read error" in msg || "write error" in msg -> FailureKind.RETRYABLE_NETWORK
                    else -> FailureKind.SECURITY_OR_AUTH
                }
            }

            is SSLException -> {
                val cause = error.cause
                val msg = error.message.orEmpty().lowercase()
                when {
                    cause is CertificateException || cause is SSLPeerUnverifiedException -> FailureKind.SECURITY_OR_AUTH
                    securityHints.any { it in msg } -> FailureKind.SECURITY_OR_AUTH
                    cause is SocketException || cause is EOFException || cause is SocketTimeoutException -> FailureKind.RETRYABLE_NETWORK
                    transportHints.any { it in msg } || "read error" in msg || "write error" in msg || "closed" in msg -> FailureKind.RETRYABLE_NETWORK
                    else -> FailureKind.SECURITY_OR_AUTH
                }
            }

            is SocketException,
            is SocketTimeoutException,
            is UnknownHostException,
            is EOFException,
            is InterruptedIOException,
            -> {
                val msg = error.message.orEmpty().lowercase()
                if (permanentIoHints.any { it in msg }) FailureKind.PERMANENT
                else FailureKind.RETRYABLE_NETWORK
            }

            is IOException -> {
                val msg = error.message.orEmpty().lowercase()
                when {
                    securityHints.any { it in msg } -> FailureKind.SECURITY_OR_AUTH
                    permanentIoHints.any { it in msg } -> FailureKind.PERMANENT
                    transportHints.any { it in msg } || msg == "closed" -> FailureKind.RETRYABLE_NETWORK
                    else -> FailureKind.PERMANENT
                }
            }

            else -> FailureKind.PERMANENT
        }
    }
}

class RetryBackoff(
    private val initialDelayMs: Long = 1_000L,
    private val maxDelayMs: Long = 60_000L,
    private val jitterFraction: Double = 0.25,
    private val random: () -> Double = Math::random,
) {
    init {
        require(initialDelayMs > 0L) { "initialDelayMs must be positive." }
        require(maxDelayMs >= initialDelayMs) { "maxDelayMs must be >= initialDelayMs." }
        require(jitterFraction in 0.0..0.9) { "jitterFraction must be in 0.0..0.9." }
    }

    fun delayForAttempt(attempt: Int): Long {
        val safeAttempt = attempt.coerceAtLeast(1)
        val exponent = (safeAttempt - 1).coerceAtMost(20)
        val raw = (initialDelayMs.toDouble() * 2.0.pow(exponent.toDouble())).coerceAtMost(maxDelayMs.toDouble())
        val sample = (random().coerceIn(0.0, 1.0) * 2.0 - 1.0) * jitterFraction
        val jittered = (raw * (1.0 + sample)).toLong()
        val floor = minOf(250L, initialDelayMs)
        return jittered.coerceIn(floor, maxDelayMs)
    }
}

enum class InterruptReason {
    NONE,
    PAUSE,
    CANCEL,
    TIMEOUT,
    FOLDER_EXCLUDED,
    CHARGING_REQUIRED,
    WORKER_STOPPED,
}

class TransferControl {
    private val pauseRequested = AtomicBoolean(false)
    private val cancelRequested = AtomicBoolean(false)
    private val timeoutRequested = AtomicBoolean(false)
    private val networkWakePending = AtomicBoolean(false)
    private val lock = Object()

    fun requestPause() {
        pauseRequested.set(true)
        synchronized(lock) { lock.notifyAll() }
    }

    fun requestCancel() {
        cancelRequested.set(true)
        synchronized(lock) { lock.notifyAll() }
    }

    fun requestTimeout() {
        timeoutRequested.set(true)
        synchronized(lock) { lock.notifyAll() }
    }

    fun notifyNetworkAvailable() {
        networkWakePending.set(true)
        synchronized(lock) { lock.notifyAll() }
    }

    fun clearNetworkWake() {
        networkWakePending.set(false)
    }

    val isPauseRequested: Boolean get() = pauseRequested.get()
    val isCancelRequested: Boolean get() = cancelRequested.get()
    val isTimeoutRequested: Boolean get() = timeoutRequested.get()
    val isStopRequested: Boolean get() = cancelRequested.get() || pauseRequested.get() || timeoutRequested.get()

    /**
     * Waits up to [durationMs], returning true if interrupted by stop request or network recovery.
     */
    fun awaitBackoff(durationMs: Long, externalStop: () -> Boolean = { false }): Boolean {
        if (durationMs <= 0L) return isStopRequested || externalStop() || networkWakePending.getAndSet(false)
        val deadlineNanos = System.nanoTime() + durationMs * 1_000_000L
        synchronized(lock) {
            while (true) {
                if (isStopRequested || externalStop()) return true
                if (networkWakePending.getAndSet(false)) return true
                val remainingMs = (deadlineNanos - System.nanoTime()) / 1_000_000L
                if (remainingMs <= 0L) return false
                try {
                    lock.wait(remainingMs)
                } catch (_: InterruptedException) {
                    Thread.currentThread().interrupt()
                    return true
                }
            }
        }
    }
}

object TransferSessionHub {
    private val listeners = CopyOnWriteArraySet<(TransferSnapshot) -> Unit>()
    private val controlLock = Any()

    @Volatile
    var snapshot: TransferSnapshot = TransferSnapshot()
        private set

    @Volatile
    var activeControl: TransferControl? = null
        private set

    fun addListener(listener: (TransferSnapshot) -> Unit) {
        listeners.add(listener)
        listener(snapshot)
    }

    fun removeListener(listener: (TransferSnapshot) -> Unit) {
        listeners.remove(listener)
    }

    fun beginSession(control: TransferControl) {
        synchronized(controlLock) {
            activeControl = control
        }
    }

    fun endSession(control: TransferControl) {
        synchronized(controlLock) {
            if (activeControl === control) {
                activeControl = null
            }
        }
    }

    fun publish(next: TransferSnapshot) {
        snapshot = next
        for (listener in listeners) {
            listener(next)
        }
    }

    fun notifyNetworkAvailable() {
        activeControl?.notifyNetworkAvailable()
    }
}
