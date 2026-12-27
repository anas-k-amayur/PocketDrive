package com.pocketdrive.mobile.backup

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.Worker
import androidx.work.WorkerParameters
import java.util.concurrent.TimeUnit

/**
 * Deferred recovery worker scheduled when an active backup outlives the foreground retry window,
 * hits Android's dataSync foreground-service timeout, or is interrupted by process termination.
 */
class BackupResumeWorker(context: Context, parameters: WorkerParameters) : Worker(context, parameters) {
    override fun doWork(): Result {
        val prefs = BackupPreferences(applicationContext)
        if (prefs.paused) return Result.success()
        if (applicationContext.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) !=
            PackageManager.PERMISSION_GRANTED
        ) {
            return Result.success()
        }

        val target = prefs.cachedDestination() ?: return Result.success()
        val hasPending = BackupStore(applicationContext).use { it.hasPendingTransfers(target) }
        if (!hasPending) {
            prefs.clearPendingScope()
            return Result.success()
        }

        // Best-effort foreground promotion so WorkManager displays progress and resists background throttling.
        runCatching {
            setForegroundAsync(
                BackupNotification.foregroundInfo(
                    applicationContext,
                    TransferSnapshot(
                        phase = TransferSessionPhase.UPLOADING,
                        scopeLabel = prefs.pendingScopeLabel ?: "Resuming backup",
                        statusText = "Resuming backup…",
                    ),
                ),
            ).get()
        }

        val runResult = TransferCoordinator.runBackupSession(
            context = applicationContext,
            automatic = false,
            requireCharging = false,
            maxActiveWaitMs = WORKER_WAIT_WINDOW_MS,
            externalStop = { isStopped || prefs.paused },
            onSnapshotUpdate = { snap ->
                BackupNotification.notify(applicationContext, snap)
            },
        )

        return when (runResult.outcome) {
            UploadRunOutcome.COMPLETED,
            UploadRunOutcome.PAUSED,
            UploadRunOutcome.CANCELLED,
            -> Result.success()
            UploadRunOutcome.HANDOFF_TO_BACKGROUND -> {
                if (prefs.paused) Result.success() else Result.retry()
            }
            UploadRunOutcome.FAILED -> Result.failure()
        }
    }

    companion object {
        const val UNIQUE_WORK_NAME = "pocketdrive-resume-backup"
        private const val WORKER_WAIT_WINDOW_MS = 60_000L

        fun enqueue(context: Context) {
            val constraints = Constraints.Builder()
                .setRequiredNetworkType(NetworkType.CONNECTED)
                .build()
            val request = OneTimeWorkRequestBuilder<BackupResumeWorker>()
                .setConstraints(constraints)
                .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 15, TimeUnit.SECONDS)
                .build()
            WorkManager.getInstance(context)
                .enqueueUniqueWork(UNIQUE_WORK_NAME, ExistingWorkPolicy.KEEP, request)
        }

        fun cancel(context: Context) {
            WorkManager.getInstance(context).cancelUniqueWork(UNIQUE_WORK_NAME)
        }
    }
}
