package com.pocketdrive.mobile.backup

import android.app.Service
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Build
import android.os.IBinder
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Task-scoped dataSync foreground service that executes user-requested and resumed media backups
 * reliably while the screen is off, the phone is locked, or the user switches apps.
 *
 * Exits immediately when the queue completes, pauses, cancels, permanently fails, or reaches
 * Android's foreground service runtime limit (onTimeout on API 35+), handing off deferred recovery
 * to BackupResumeWorker so progress is never lost.
 */
class BackupTransferService : Service() {
    private val worker = Executors.newSingleThreadExecutor()
    private val running = AtomicBoolean(false)
    private val cancelPending = AtomicBoolean(false)
    private var connectivity: ConnectivityManager? = null
    private var networkCallback: ConnectivityManager.NetworkCallback? = null
    @Volatile private var serviceDestroyed = false
    @Volatile private var activeControl: TransferControl? = null

    override fun onCreate() {
        super.onCreate()
        BackupNotification.ensureChannel(this)
        registerNetworkCallback()
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val action = intent?.action ?: ACTION_START
        when (action) {
            ACTION_PAUSE -> {
                TransferCoordinator.requestPause(this)
                if (!running.get()) {
                    stopSelfWithDetachedNotification()
                }
                return START_NOT_STICKY
            }
            ACTION_CANCEL -> {
                startForegroundCompat(
                    TransferSnapshot(
                        phase = TransferSessionPhase.RETRYING,
                        statusText = "Canceling backup…",
                    ),
                )
                cancelPending.set(true)
                TransferCoordinator.requestCancel(this)
                if (!running.get() && cancelPending.getAndSet(false)) {
                    worker.execute {
                        try {
                            TransferCoordinator.cancelQueuedTransfers(applicationContext)
                        } finally {
                            stopForegroundAndSelf(detach = true)
                        }
                    }
                }
                return START_NOT_STICKY
            }
            ACTION_START, ACTION_RESUME -> {
                BackupPreferences(this).paused = false
                val initialSnap = TransferSessionHub.snapshot.let { existing ->
                    if (existing.isRunning) existing
                    else TransferSnapshot(
                        phase = TransferSessionPhase.UPLOADING,
                        scopeLabel = BackupPreferences(this).pendingScopeLabel ?: "Backing up included folders",
                        statusText = "Preparing backup…",
                    )
                }
                startForegroundCompat(initialSnap)
                TransferSessionHub.notifyNetworkAvailable()
                if (running.compareAndSet(false, true)) {
                    worker.execute { executeTransfers() }
                }
                return START_NOT_STICKY
            }
            else -> return START_NOT_STICKY
        }
    }

    override fun onTimeout(startId: Int, fgsType: Int) {
        // Android 15+ (API 35+) enforces a 6-hour/24h quota on dataSync foreground services.
        // Hand off cleanly to WorkManager before the platform throws ForegroundServiceDidNotStopInTimeException.
        activeControl?.requestTimeout()
        if (!BackupPreferences(this).paused) {
            BackupResumeWorker.enqueue(this)
        }
        val handoffSnap = TransferSessionHub.snapshot.copy(
            phase = TransferSessionPhase.WAITING_FOR_SERVER,
            statusText = "Paused by Android time limit · will resume automatically",
            bytesPerSecond = 0L,
            updatedAtMs = System.currentTimeMillis(),
        )
        TransferSessionHub.publish(handoffSnap)
        BackupNotification.notify(this, handoffSnap)
        stopForegroundAndSelf(detach = true)
    }

    override fun onTaskRemoved(rootIntent: Intent?) {
        // Deliberately do NOT stop active backups when the user swipes PocketDrive away from Recents.
        super.onTaskRemoved(rootIntent)
    }

    override fun onDestroy() {
        serviceDestroyed = true
        unregisterNetworkCallback()
        worker.shutdown()
        super.onDestroy()
    }

    private fun executeTransfers() {
        var detachNotification = true
        try {
            val result = TransferCoordinator.runBackupSession(
                context = applicationContext,
                automatic = false,
                requireCharging = false,
                maxActiveWaitMs = ACTIVE_WAIT_WINDOW_MS,
                waitForLockMs = 10_000L,
                externalStop = { serviceDestroyed },
                onSnapshotUpdate = { snap ->
                    if (!serviceDestroyed) {
                        BackupNotification.notify(applicationContext, snap)
                    }
                },
                onControlCreated = { control ->
                    activeControl = control
                },
            )
            if (result.outcome == UploadRunOutcome.CANCELLED || cancelPending.getAndSet(false)) {
                detachNotification = true
                TransferCoordinator.cancelQueuedTransfers(applicationContext)
            } else when (result.outcome) {
                UploadRunOutcome.CANCELLED -> Unit
                UploadRunOutcome.COMPLETED -> {
                    detachNotification = true
                    val finalSnap = TransferSessionHub.snapshot
                    if (finalSnap.completedFiles == 0 && finalSnap.failedFilesCount() == 0 && result.failedCount == 0) {
                        BackupNotification.notify(applicationContext, finalSnap)
                    } else if (result.failedCount > 0) {
                        BackupNotification.notify(
                            applicationContext,
                            finalSnap.copy(
                                statusText = "${result.completedCount} backed up · ${result.failedCount} failed",
                                errorMessage = "${result.failedCount} file(s) could not be backed up.",
                            ),
                        )
                    } else {
                        BackupNotification.notify(applicationContext, finalSnap)
                    }
                }
                UploadRunOutcome.PAUSED,
                UploadRunOutcome.HANDOFF_TO_BACKGROUND,
                UploadRunOutcome.FAILED,
                -> {
                    detachNotification = true
                    BackupNotification.notify(applicationContext, TransferSessionHub.snapshot)
                }
            }
        } catch (error: Exception) {
            val failSnap = TransferSessionHub.snapshot.copy(
                phase = TransferSessionPhase.FAILED,
                statusText = "Backup interrupted",
                errorMessage = error.message?.take(160) ?: "PocketDrive could not finish the backup.",
                bytesPerSecond = 0L,
                updatedAtMs = System.currentTimeMillis(),
            )
            TransferSessionHub.publish(failSnap)
            BackupNotification.notify(applicationContext, failSnap)
        } finally {
            activeControl = null
            running.set(false)
            stopForegroundAndSelf(detach = detachNotification)
        }
    }

    private fun TransferSnapshot.failedFilesCount(): Int = if (phase == TransferSessionPhase.FAILED) 1 else 0

    private fun startForegroundCompat(snapshot: TransferSnapshot) {
        val notification = BackupNotification.build(this, snapshot)
        if (Build.VERSION.SDK_INT >= 29) {
            startForeground(
                BackupNotification.NOTIFICATION_ID,
                notification,
                ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC,
            )
        } else {
            startForeground(BackupNotification.NOTIFICATION_ID, notification)
        }
    }

    private fun stopSelfWithDetachedNotification() {
        stopForegroundAndSelf(detach = true)
    }

    private fun stopForegroundAndSelf(detach: Boolean) {
        if (detach) {
            stopForeground(STOP_FOREGROUND_DETACH)
        } else {
            stopForeground(STOP_FOREGROUND_REMOVE)
        }
        stopSelf()
    }

    private fun registerNetworkCallback() {
        val cm = getSystemService(ConnectivityManager::class.java) ?: return
        connectivity = cm
        // Do NOT require NET_CAPABILITY_INTERNET so router-free hotspots trigger recovery immediately.
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
            .build()
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                TransferSessionHub.notifyNetworkAvailable()
            }

            override fun onCapabilitiesChanged(network: Network, networkCapabilities: NetworkCapabilities) {
                if (networkCapabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) ||
                    networkCapabilities.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
                ) {
                    TransferSessionHub.notifyNetworkAvailable()
                }
            }
        }
        networkCallback = callback
        runCatching { cm.registerNetworkCallback(request, callback) }
    }

    private fun unregisterNetworkCallback() {
        val callback = networkCallback ?: return
        networkCallback = null
        runCatching { connectivity?.unregisterNetworkCallback(callback) }
    }

    companion object {
        const val ACTION_START = "com.pocketdrive.mobile.service.START_BACKUP"
        const val ACTION_RESUME = "com.pocketdrive.mobile.service.RESUME_BACKUP"
        const val ACTION_PAUSE = "com.pocketdrive.mobile.service.PAUSE_BACKUP"
        const val ACTION_CANCEL = "com.pocketdrive.mobile.service.CANCEL_BACKUP"
        private const val ACTIVE_WAIT_WINDOW_MS = 5 * 60_000L

        fun start(context: Context): Boolean {
            val intent = Intent(context, BackupTransferService::class.java).apply {
                action = ACTION_START
            }
            return try {
                context.startForegroundService(intent)
                true
            } catch (_: RuntimeException) {
                // On API 31+, background callers may be denied FGS start; fall back to WorkManager recovery.
                BackupResumeWorker.enqueue(context)
                false
            }
        }

        fun resume(context: Context): Boolean {
            BackupPreferences(context).paused = false
            val intent = Intent(context, BackupTransferService::class.java).apply {
                action = ACTION_RESUME
            }
            return try {
                context.startForegroundService(intent)
                true
            } catch (_: RuntimeException) {
                BackupResumeWorker.enqueue(context)
                false
            }
        }

        fun pause(context: Context) {
            TransferCoordinator.requestPause(context)
        }

        fun cancel(context: Context) {
            if (TransferCoordinator.isRunning()) {
                val intent = Intent(context, BackupTransferService::class.java).apply {
                    action = ACTION_CANCEL
                }
                val delivered = runCatching { context.startForegroundService(intent); true }.getOrDefault(false)
                if (!delivered) {
                    TransferCoordinator.requestCancel(context)
                    Executors.newSingleThreadExecutor().execute {
                        TransferCoordinator.cancelQueuedTransfers(context.applicationContext)
                    }
                }
            } else {
                TransferCoordinator.requestCancel(context)
                Executors.newSingleThreadExecutor().execute {
                    TransferCoordinator.cancelQueuedTransfers(context.applicationContext)
                }
            }
        }
    }
}

/**
 * Handles Pause, Resume, and Cancel actions from the backup notification without risking
 * ForegroundServiceDidNotStartInTimeException when the service is already stopped.
 */
class TransferActionReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (intent.action) {
            BackupNotification.ACTION_PAUSE -> {
                TransferCoordinator.requestPause(context)
            }
            BackupNotification.ACTION_RESUME -> {
                BackupTransferService.resume(context)
            }
            BackupNotification.ACTION_CANCEL -> {
                TransferCoordinator.requestCancel(context)
                val pendingResult = goAsync()
                Executors.newSingleThreadExecutor().execute {
                    try {
                        TransferCoordinator.cancelQueuedTransfers(context.applicationContext)
                    } finally {
                        pendingResult.finish()
                    }
                }
            }
        }
    }
}
