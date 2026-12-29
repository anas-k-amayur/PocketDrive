package com.pocketdrive.mobile.places

import android.content.Context
import android.os.CancellationSignal
import android.os.OperationCanceledException
import android.os.SystemClock
import androidx.work.*
import com.pocketdrive.mobile.backup.BackupEngine
import com.pocketdrive.mobile.backup.BackupStore
import com.pocketdrive.mobile.connection.ServerConnection
import com.pocketdrive.mobile.transport.ApiFailure
import java.util.concurrent.TimeUnit
import java.util.concurrent.locks.ReentrantLock

class PlaceWorker(context: Context, parameters: WorkerParameters): Worker(context,parameters) {
    private val signal = CancellationSignal()
    override fun onStopped() { signal.cancel() }

    override fun doWork(): Result {
        val app = applicationContext
        val prefs = Places.prefs(app)
        if (PERIODIC in tags) {
            if (prefs.getBoolean("indexing",false)) refresh(app)
            else if (prefs.getBoolean("sync",false)) syncSoon(app)
            return Result.success()
        }
        if (!lock.tryLock()) return Result.retry()
        try {
            if (BackupEngine.operations.isLocked) return Result.retry()
            BackupStore(app).use { store ->
                val repo = Places(app,store,null,signal)
                if (SYNC !in tags && prefs.getBoolean("indexing",false)) {
                    val index = LocationIndex(repo)
                    val deadline = SystemClock.elapsedRealtime() + 360_000
                    if (!prefs.getBoolean("scanned",false)) {
                        index.discover()
                        publish()
                        if (!prefs.getBoolean("scanned",false)) return Result.retry()
                    }
                    if (!index.extract(deadline)) return Result.retry()
                    repo.fillCache()
                }
                if (prefs.getBoolean("sync",false)) {
                    val connection = ServerConnection(app)
                    if (connection.last()!=null && connection.isLocalNetworkAvailable()) {
                        val session = connection.connect()
                        val places = Places(app,store,session,signal)
                        LocationIndex(places).attach()
                        places.sync()
                    }
                }
            }
            return Result.success()
        } catch (_: OperationCanceledException) {
            return Result.success()
        } catch (error: ApiFailure) {
            if (error.status==401) {
                val server = runCatching { ServerConnection(app).last()?.id }.getOrNull()
                if (server!=null) BackupStore(app).use { it.upsertFolders(server,emptyList()) }
            }
            return if (error.status>=500 && runAttemptCount<4) Result.retry() else Result.success()
        } catch (_: Exception) {
            return if (runAttemptCount<4) Result.retry() else Result.failure()
        } finally { publish(); lock.unlock() }
    }

    private fun publish() {
        Places.prefs(applicationContext).edit().putLong("result_version",SystemClock.elapsedRealtimeNanos()).apply()
    }

    companion object {
        private const val INDEX = "places-index"
        private const val SYNC = "places-sync"
        private const val PERIODIC = "places-periodic"
        private val lock = ReentrantLock()
        private val limits = Constraints.Builder().setRequiresBatteryNotLow(true).build()

        fun enable(c: Context, enabled: Boolean, rebuild: Boolean) {
            val prefs = Places.prefs(c)
            prefs.edit().putBoolean("indexing",enabled).putBoolean("rebuild",rebuild).apply()
            val work = WorkManager.getInstance(c)
            if (!enabled || rebuild) work.cancelUniqueWork(INDEX)
            if (enabled) refresh(c)
            else if (!prefs.getBoolean("sync",false)) work.cancelUniqueWork(PERIODIC)
        }

        private fun periodic(c: Context) {
            WorkManager.getInstance(c).enqueueUniquePeriodicWork(PERIODIC,ExistingPeriodicWorkPolicy.KEEP,
                PeriodicWorkRequestBuilder<PlaceWorker>(4,TimeUnit.HOURS).addTag(PERIODIC).setConstraints(limits).build())
        }

        fun syncSoon(c: Context) {
            if (!Places.prefs(c).getBoolean("sync",false)) return
            periodic(c)
            WorkManager.getInstance(c).enqueueUniqueWork(SYNC,ExistingWorkPolicy.KEEP,
                OneTimeWorkRequestBuilder<PlaceWorker>().addTag(SYNC).setConstraints(limits).build())
        }

        @Synchronized fun refresh(c: Context) {
            val prefs = Places.prefs(c)
            val partial = !Places.fullAccess(c)
            val stamp = prefs.getLong("epoch",0)+1
            if (partial) prefs.edit().putLong("seen",stamp).apply()
            if (!prefs.getBoolean("indexing",false)) {
                if (prefs.getBoolean("sync",false)) syncSoon(c)
                return
            }
            prefs.edit().putLong("epoch",stamp).putBoolean("scanned",false).apply()
            periodic(c)
            WorkManager.getInstance(c).enqueueUniqueWork(INDEX,
                if (partial) ExistingWorkPolicy.REPLACE else ExistingWorkPolicy.KEEP,
                OneTimeWorkRequestBuilder<PlaceWorker>().setConstraints(limits)
                    .setBackoffCriteria(BackoffPolicy.LINEAR,20,TimeUnit.SECONDS).build())
        }
    }
}
