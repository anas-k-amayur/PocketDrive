package com.pocketdrive.mobile.backup

import android.content.Context
import android.net.wifi.WifiManager
import android.os.PowerManager
import android.os.SystemClock
import com.pocketdrive.mobile.connection.ConnectedServer
import com.pocketdrive.mobile.connection.ServerConnection
import com.pocketdrive.mobile.gallery.LocalMedia
import com.pocketdrive.mobile.transport.TransferStatus
import java.io.InputStream
import java.util.concurrent.atomic.AtomicReference

/**
 * Coordinates background transfer execution across BackupTransferService, BackupResumeWorker,
 * and AutomaticBackup so only one transfer loop runs at a time and all share a single notification
 * and durable SQLite transfer state.
 */
object TransferCoordinator {
    private const val WAKE_LOCK_TIMEOUT_MS = 15 * 60_000L
    private const val MIN_NOTIFY_INTERVAL_MS = 350L

    private val activeRunnerRef = AtomicReference<Thread?>(null)

    fun isRunning(): Boolean = BackupEngine.operations.isLocked && TransferSessionHub.snapshot.isRunning

    fun requestPause(context: Context) {
        val prefs = BackupPreferences(context)
        prefs.paused = true
        TransferSessionHub.activeControl?.requestPause()
        BackupResumeWorker.cancel(context)
        val snap = TransferSessionHub.snapshot
        if (snap.isRunning || snap.phase == TransferSessionPhase.WAITING_FOR_NETWORK || snap.phase == TransferSessionPhase.WAITING_FOR_SERVER) {
            val pausedSnap = snap.copy(
                phase = TransferSessionPhase.PAUSED,
                statusText = "Backup paused",
                bytesPerSecond = 0L,
                updatedAtMs = System.currentTimeMillis(),
            )
            TransferSessionHub.publish(pausedSnap)
            BackupNotification.notify(context, pausedSnap)
        }
    }

    fun requestCancel(context: Context) {
        val prefs = BackupPreferences(context)
        prefs.paused = true
        prefs.clearPendingScope()
        TransferSessionHub.activeControl?.requestCancel()
        BackupResumeWorker.cancel(context)
        val cancelledSnap = TransferSessionHub.snapshot.copy(
            phase = TransferSessionPhase.CANCELLED,
            statusText = "Backup canceled",
            bytesPerSecond = 0L,
            updatedAtMs = System.currentTimeMillis(),
        )
        TransferSessionHub.publish(cancelledSnap)
        BackupNotification.notify(context, cancelledSnap)
    }

    fun cancelQueuedTransfers(context: Context) {
        val app = context.applicationContext
        val prefs = BackupPreferences(app)
        prefs.paused = true
        prefs.clearPendingScope()
        TransferSessionHub.activeControl?.requestCancel()
        BackupResumeWorker.cancel(app)

        BackupEngine.operations.lock()
        try {
            BackupStore(app).use { store ->
                val cached = prefs.cachedDestination()
                val session = runCatching { ServerConnection(app).connect() }.getOrNull()
                val engine = BackupEngine(app, store)
                if (session != null) {
                    runCatching { engine.cancel(session) }.onFailure {
                        engine.cancelLocalOnly(engine.destination(session))
                    }
                }
                if (cached != null && (session == null || engine.destination(session) != cached)) {
                    engine.cancelLocalOnly(cached)
                }
            }
        } finally {
            BackupEngine.operations.unlock()
        }

        val cancelledSnap = TransferSnapshot(
            phase = TransferSessionPhase.CANCELLED,
            statusText = "Backup canceled",
            updatedAtMs = System.currentTimeMillis(),
        )
        TransferSessionHub.publish(cancelledSnap)
        BackupNotification.notify(app, cancelledSnap)
    }

    fun runBackupSession(
        context: Context,
        automatic: Boolean,
        requireCharging: Boolean,
        maxActiveWaitMs: Long,
        waitForLockMs: Long = 0L,
        scopeLabelOverride: String? = null,
        externalStop: () -> Boolean = { false },
        onSnapshotUpdate: ((TransferSnapshot) -> Unit)? = null,
        onControlCreated: ((TransferControl) -> Unit)? = null,
    ): UploadRunResult {
        val app = context.applicationContext
        val prefs = BackupPreferences(app)
        if (prefs.paused) {
            return UploadRunResult(UploadRunOutcome.PAUSED, 0, 0, 0, "Backup paused")
        }
        if (automatic && !prefs.automatic) {
            return UploadRunResult(UploadRunOutcome.COMPLETED, 0, 0, 0)
        }
        val acquired = if (waitForLockMs > 0L) {
            runCatching { BackupEngine.operations.tryLock(waitForLockMs, java.util.concurrent.TimeUnit.MILLISECONDS) }.getOrDefault(false)
        } else {
            BackupEngine.operations.tryLock()
        }
        if (!acquired) {
            return UploadRunResult(UploadRunOutcome.HANDOFF_TO_BACKGROUND, 0, 0, 0, "Another backup operation is running.")
        }

        val control = TransferControl()
        TransferSessionHub.beginSession(control)
        onControlCreated?.invoke(control)
        activeRunnerRef.set(Thread.currentThread())

        val power = app.getSystemService(PowerManager::class.java)
        val wifi = app.applicationContext.getSystemService(WifiManager::class.java)
        val wakeLock = power?.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "pocketdrive:backup-transfer")?.apply {
            setReferenceCounted(false)
        }
        @Suppress("DEPRECATION")
        val wifiLock = wifi?.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "pocketdrive:backup-wifi")?.apply {
            setReferenceCounted(false)
        }

        var locksHeld = false
        fun acquireTransferLocks() {
            if (locksHeld) return
            runCatching { wakeLock?.acquire(WAKE_LOCK_TIMEOUT_MS) }
            runCatching { wifiLock?.acquire() }
            locksHeld = true
        }

        fun renewWakeLock() {
            if (!locksHeld) return
            runCatching { wakeLock?.acquire(WAKE_LOCK_TIMEOUT_MS) }
        }

        fun releaseTransferLocks() {
            if (!locksHeld) return
            locksHeld = false
            runCatching { if (wifiLock?.isHeld == true) wifiLock.release() }
            runCatching { if (wakeLock?.isHeld == true) wakeLock.release() }
        }

        var lastNotifyElapsed = 0L
        var lastPhase: TransferSessionPhase? = null
        fun publishSnapshot(snapshot: TransferSnapshot, forceNotify: Boolean = false) {
            TransferSessionHub.publish(snapshot)
            val now = SystemClock.elapsedRealtime()
            val phaseChanged = snapshot.phase != lastPhase
            if (forceNotify || phaseChanged || now - lastNotifyElapsed >= MIN_NOTIFY_INTERVAL_MS) {
                lastPhase = snapshot.phase
                lastNotifyElapsed = now
                onSnapshotUpdate?.invoke(snapshot)
            }
            if (snapshot.isWaiting || !snapshot.isRunning) {
                releaseTransferLocks()
            } else {
                acquireTransferLocks()
                renewWakeLock()
            }
        }

        val connections = ServerConnection(app)
        val coordinator = ResumableUploadCoordinator(
            backoff = RetryBackoff(initialDelayMs = 1_500L, maxDelayMs = 60_000L, jitterFraction = 0.25),
            maxActiveWaitMs = maxActiveWaitMs,
            isNetworkAvailable = connections::isLocalNetworkAvailable,
        )

        return try {
            val label = scopeLabelOverride ?: prefs.pendingScopeLabel ?: if (automatic) "Automatic backup" else "Backing up included folders"
            BackupStore(app).use { store ->
                val engine = BackupEngine(app, store)
                var cachedLocalByKey = emptyMap<String, LocalMedia>()

                val result = coordinator.run(
                    initialSession = null,
                    connect = {
                        val connected = connections.connect()
                        prefs.connection(connected.trusted.id, connected.trusted.name, connected.storage)
                        AndroidTransferSession(connected)
                    },
                    recordStoreFor = { session ->
                        val androidSession = session as AndroidTransferSession
                        val target = engine.destination(androidSession.connected)
                        AndroidUploadRecordStore(engine, store, target, androidSession.connected) { cachedLocalByKey[it] }
                    },
                    listMedia = {
                        val local = engine.catalog.scan()
                        store.index(local)
                        cachedLocalByKey = local.associateBy { it.key }
                        local.map { it.toUploadItem() }
                    },
                    openStream = { item ->
                        val media = cachedLocalByKey[item.key] ?: engine.catalog.find(item.key)
                            ?: throw java.io.IOException("This media is unavailable.")
                        engine.openOriginalStream(media)
                    },
                    validateItemStillMatches = { item ->
                        engine.catalog.find(item.key)?.let { it.toUploadItem().signature == item.signature } == true
                    },
                    allowAutomatic = { item ->
                        prefs.automatic && prefs.albumEnabled(item.albumKey) &&
                            (!requireCharging || AutomaticBackup.chargingAllowed(app, prefs))
                    },
                    allowFolder = { item -> prefs.albumEnabled(item.albumKey) },
                    scopeFilter = { item ->
                        if (automatic) {
                            true
                        } else {
                            val scope = prefs.pendingScopeKeys
                            scope == null || item.key in scope
                        }
                    },
                    scopeLabel = label,
                    control = control,
                    externalStop = { externalStop() || prefs.paused },
                    onSnapshot = { snap ->
                        publishSnapshot(snap, forceNotify = !snap.isRunning || snap.isWaiting)
                    },
                    onReconcileOnReconnect = { session, uploadItems ->
                        val connected = (session as AndroidTransferSession).connected
                        val local = uploadItems.mapNotNull { cachedLocalByKey[it.key] }
                        engine.reconcile(connected, local)
                        if (automatic && connected.storage.optBoolean("available") &&
                            prefs.automatic && AutomaticBackup.chargingAllowed(app, prefs)
                        ) {
                            val target = engine.destination(connected)
                            val saved = store.records(target)
                            val candidates = local.map {
                                BackupCandidate(it.key, it.albumKey, it.album, it.size, saved[it.key]?.status ?: BackupStatus.NOT_BACKED_UP)
                            }
                            val autoKeys = BackupSelectionPolicy.eligibleForAutomaticBackup(candidates, prefs::albumEnabled).toSet()
                            engine.queue(target, local.filter { it.key in autoKeys }, automatic = true)
                        }
                    },
                )

                when (result.outcome) {
                    UploadRunOutcome.COMPLETED -> {
                        if (result.remainingCount == 0 && !automatic) {
                            prefs.clearPendingScope()
                        } else if (result.remainingCount == 0 && prefs.pendingScopeKeys != null) {
                            val target = prefs.cachedDestination()
                            if (target == null || !store.hasPendingTransfers(target)) {
                                prefs.clearPendingScope()
                            }
                        }
                        if (result.remainingCount == 0) {
                            BackupResumeWorker.cancel(app)
                        }
                    }
                    UploadRunOutcome.CANCELLED -> {
                        prefs.clearPendingScope()
                        BackupResumeWorker.cancel(app)
                    }
                    UploadRunOutcome.PAUSED -> {
                        BackupResumeWorker.cancel(app)
                    }
                    UploadRunOutcome.HANDOFF_TO_BACKGROUND -> {
                        if (!prefs.paused) {
                            BackupResumeWorker.enqueue(app)
                        }
                    }
                    UploadRunOutcome.FAILED -> Unit
                }
                result
            }
        } finally {
            releaseTransferLocks()
            activeRunnerRef.set(null)
            TransferSessionHub.endSession(control)
            BackupEngine.operations.unlock()
        }
    }

    private class AndroidTransferSession(val connected: ConnectedServer) : TransferServerSession {
        override val serverId: String get() = connected.trusted.id
        override val destinationId: String get() = connected.storage.optString("id")
        override val destinationName: String get() = connected.storage.optString("name", "Windows backup drive")
        override val destinationAvailable: Boolean get() = connected.storage.optBoolean("available", false)
        override fun openClient(): TransferClient = connected.open()
        override fun refreshAvailability(): Boolean =
            runCatching { connected.open().use { it.storage().optBoolean("available", false) } }.getOrDefault(false)
    }

    private class AndroidUploadRecordStore(
        private val engine: BackupEngine,
        private val store: BackupStore,
        private val target: Destination,
        private val connected: ConnectedServer,
        private val lookupMedia: (String) -> LocalMedia?,
    ) : UploadRecordStore {
        override fun records(): Map<String, BackupRecord> = store.records(target)
        override fun record(key: String): BackupRecord? = store.records(target)[key]
        override fun save(row: BackupRecord) { store.save(target, row) }
        override fun cachedHash(item: UploadItem): String? = lookupMedia(item.key)?.let(store::hash)
        override fun saveHash(item: UploadItem, hash: String) { lookupMedia(item.key)?.let { store.saveHash(it, hash) } }
        override fun clearHash(item: UploadItem) { lookupMedia(item.key)?.let(store::clearHash) }
        override fun onUploadVerified(
            session: TransferServerSession,
            item: UploadItem,
            status: TransferStatus,
            hash: String,
            nowMs: Long,
        ) {
            store.saveReplica(
                RemoteReplica(
                    serverId = target.server,
                    locationId = target.id,
                    replicaId = status.id,
                    assetId = status.id,
                    folderId = "",
                    sha256 = hash,
                    size = item.size,
                    state = "verified",
                    backedUpAt = nowMs,
                    verifiedAt = nowMs,
                ),
            )
            store.saveManifestEntry(
                target.server,
                RemoteMedia(
                    id = status.id,
                    key = item.key,
                    name = item.name,
                    path = item.relativePath,
                    album = item.album,
                    mime = item.mime,
                    captured = item.capturedAt,
                    modified = item.modifiedAt,
                    size = item.size,
                    hash = hash,
                    backedUp = nowMs,
                    verified = nowMs,
                    state = "verified",
                    locationId = target.id,
                    assetId = status.id,
                    locationName = connected.storage.optString("name", ""),
                ),
            )
            lookupMedia(item.key)?.let { engine.cacheLocalThumbnail(it, hash) }
        }
    }
}

fun LocalMedia.toUploadItem() = UploadItem(
    key = key,
    name = name,
    relativePath = relativePath,
    album = album,
    mime = mime,
    size = size,
    capturedAt = capturedAt,
    modifiedAt = modifiedAt,
    signature = signature(),
    albumKey = albumKey,
)
