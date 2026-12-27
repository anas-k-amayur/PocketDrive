package com.pocketdrive.mobile.backup

import android.Manifest
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.os.BatteryManager
import androidx.work.Constraints
import androidx.work.ExistingPeriodicWorkPolicy
import androidx.work.PeriodicWorkRequest
import androidx.work.WorkManager
import androidx.work.Worker
import androidx.work.WorkerParameters
import com.pocketdrive.mobile.connection.ServerConnection
import java.util.concurrent.TimeUnit

class AutomaticBackup(context: Context, parameters: WorkerParameters) : Worker(context, parameters) {
    override fun doWork(): Result {
        val preferences = BackupPreferences(applicationContext)
        if (!preferences.automatic || preferences.paused) return Result.success()
        if (applicationContext.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) !=
            PackageManager.PERMISSION_GRANTED) return Result.success()
        if (!BackupEngine.operations.tryLock()) return Result.retry()
        return try {
            val session = try {
                ServerConnection(applicationContext).connect()
            } catch (_: java.io.IOException) {
                return Result.success()
            }
            preferences.connection(session.trusted.id, session.trusted.name, session.storage)
            if (!session.storage.getBoolean("available")) return Result.success()
            BackupStore(applicationContext).use { store ->
                val engine = BackupEngine(applicationContext, store)
                val media = engine.catalog.scan()
                engine.reconcile(session, media)
                val destination = engine.destination(session)
                val records = store.records(destination)
                val candidates = media.map {
                    BackupCandidate(it.key, it.albumKey, it.album, it.size, records[it.key]?.status ?: "not_backed_up")
                }
                val eligibleKeys = BackupSelectionPolicy.eligibleForAutomaticBackup(candidates, preferences::albumEnabled).toSet()
                engine.queue(destination, media.filter { it.key in eligibleKeys }, automatic = true)
                engine.uploadQueue(
                    session,
                    media,
                    paused = { isStopped || preferences.paused || !preferences.automatic || !chargingAllowed(applicationContext, preferences) },
                    allowAutomatic = { preferences.albumEnabled(it.albumKey) },
                    allowFolder = { preferences.albumEnabled(it.albumKey) },
                    scopeFilter = { preferences.albumEnabled(it.albumKey) },
                ) { _, _ -> }
            }
            Result.success()
        } catch (_: java.io.IOException) {
            Result.retry()
        } catch (_: SecurityException) {
            Result.success()
        } finally {
            BackupEngine.operations.unlock()
        }
    }

    companion object {
        fun schedule(context: Context, preferences: BackupPreferences) {
            val work = WorkManager.getInstance(context)
            if (!preferences.automatic) {
                work.cancelUniqueWork("automatic-media-backup")
                return
            }
            val constraints = Constraints.Builder().setRequiresCharging(preferences.charging).build()
            val request = PeriodicWorkRequest.Builder(AutomaticBackup::class.java, 15, TimeUnit.MINUTES)
                .setConstraints(constraints).build()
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
