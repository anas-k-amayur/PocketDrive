package com.pocketdrive.mobile.backup

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.BatteryManager
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.ExistingPeriodicWorkPolicy
import androidx.work.NetworkType
import androidx.work.PeriodicWorkRequest
import androidx.work.WorkManager
import androidx.work.Worker
import androidx.work.WorkerParameters
import java.util.concurrent.TimeUnit

class AutomaticBackup(context: Context, parameters: WorkerParameters) : Worker(context, parameters) {
    override fun doWork(): Result {
        val preferences = BackupPreferences(applicationContext)
        if (!preferences.automatic || preferences.paused) return Result.success()
        if (applicationContext.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) !=
            PackageManager.PERMISSION_GRANTED) return Result.success()
        if (!chargingAllowed(applicationContext, preferences)) return Result.retry()

        // Best-effort foreground promotion so automatic backups resist throttling and Doze cuts.
        runCatching {
            setForegroundAsync(
                BackupNotification.foregroundInfo(
                    applicationContext,
                    TransferSnapshot(
                        phase = TransferSessionPhase.UPLOADING,
                        scopeLabel = "Automatic backup",
                        statusText = "Checking for new media…",
                    ),
                ),
            ).get()
        }

        return try {
            val result = TransferCoordinator.runBackupSession(
                context = applicationContext,
                automatic = true,
                requireCharging = preferences.charging,
                maxActiveWaitMs = 45_000L,
                externalStop = { isStopped || preferences.paused || !preferences.automatic || !chargingAllowed(applicationContext, preferences) },
                onSnapshotUpdate = { snap ->
                    if (snap.totalFiles > 0 || !snap.isRunning) {
                        BackupNotification.notify(applicationContext, snap)
                    }
                },
            )
            when (result.outcome) {
                UploadRunOutcome.COMPLETED,
                UploadRunOutcome.PAUSED,
                UploadRunOutcome.CANCELLED,
                -> Result.success()
                UploadRunOutcome.HANDOFF_TO_BACKGROUND -> {
                    if (preferences.paused || !preferences.automatic) Result.success() else Result.retry()
                }
                UploadRunOutcome.FAILED -> {
                    // Periodic work retries later without spinning on permanent auth/certificate failures.
                    Result.success()
                }
            }
        } catch (_: SecurityException) {
            Result.success()
        }
    }

    companion object {
        fun schedule(context: Context, preferences: BackupPreferences) {
            val work = WorkManager.getInstance(context)
            if (!preferences.automatic) {
                work.cancelUniqueWork("automatic-media-backup")
                return
            }
            val constraints = Constraints.Builder()
                .setRequiredNetworkType(NetworkType.CONNECTED)
                .setRequiresCharging(preferences.charging)
                .build()
            val request = PeriodicWorkRequest.Builder(AutomaticBackup::class.java, 15, TimeUnit.MINUTES)
                .setConstraints(constraints)
                .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 15, TimeUnit.SECONDS)
                .build()
            work.enqueueUniquePeriodicWork("automatic-media-backup", ExistingPeriodicWorkPolicy.UPDATE, request)
        }

        fun chargingAllowed(context: Context, preferences: BackupPreferences): Boolean {
            if (!preferences.charging) return true
            val state = context.registerReceiver(null, IntentFilter(Intent.ACTION_BATTERY_CHANGED))
                ?.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
            return state == BatteryManager.BATTERY_STATUS_CHARGING || state == BatteryManager.BATTERY_STATUS_FULL
        }
    }
}
