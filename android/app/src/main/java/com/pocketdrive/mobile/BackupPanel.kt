package com.pocketdrive.mobile

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.content.pm.PackageManager
import android.database.ContentObserver
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.InsetDrawable
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.text.TextUtils
import android.text.format.DateFormat
import android.text.format.Formatter
import android.view.View
import android.widget.Button
import android.widget.CheckBox
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.ScrollView
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast
import com.google.zxing.integration.android.IntentIntegrator
import com.pocketdrive.mobile.backup.AuthorizedFolder
import com.pocketdrive.mobile.backup.AutomaticBackup
import com.pocketdrive.mobile.backup.BackupCandidate
import com.pocketdrive.mobile.backup.BackupDeleteResult
import com.pocketdrive.mobile.backup.BackupDeletionPlanner
import com.pocketdrive.mobile.backup.BackupEngine
import com.pocketdrive.mobile.backup.BackupPreferences
import com.pocketdrive.mobile.backup.BackupRecord
import com.pocketdrive.mobile.backup.BackupSelectionPolicy
import com.pocketdrive.mobile.backup.BackupStatus
import com.pocketdrive.mobile.backup.BackupStatusRollup
import com.pocketdrive.mobile.backup.BackupStore
import com.pocketdrive.mobile.backup.BackupResumeWorker
import com.pocketdrive.mobile.backup.BackupTransferService
import com.pocketdrive.mobile.backup.DeletableItemDescriptor
import com.pocketdrive.mobile.backup.Destination
import com.pocketdrive.mobile.backup.FolderBackupPlan
import com.pocketdrive.mobile.backup.OfflineLibraryItem
import com.pocketdrive.mobile.backup.OfflineLibraryModel
import com.pocketdrive.mobile.backup.RemoteLibrary
import com.pocketdrive.mobile.backup.RemoteMedia
import com.pocketdrive.mobile.backup.RemoteThumbnailCache
import com.pocketdrive.mobile.backup.StorageLocation
import com.pocketdrive.mobile.backup.TransferSessionHub
import com.pocketdrive.mobile.backup.TransferSessionPhase
import com.pocketdrive.mobile.backup.TransferSnapshot
import com.pocketdrive.mobile.backup.signature
import com.pocketdrive.mobile.connection.ConnectedServer
import com.pocketdrive.mobile.connection.PairingQr
import com.pocketdrive.mobile.connection.QrScannerActivity
import com.pocketdrive.mobile.connection.ServerConnection
import com.pocketdrive.mobile.gallery.GalleryColors
import com.pocketdrive.mobile.gallery.LocalMedia
import com.pocketdrive.mobile.gallery.dp
import com.pocketdrive.mobile.gallery.ripple
import com.pocketdrive.mobile.gallery.rounded
import com.pocketdrive.mobile.transport.ApiFailure
import org.json.JSONException
import java.util.Date
import java.util.concurrent.Executors
import kotlin.concurrent.withLock

class BackupPanel(private val activity: Activity) {
    private val preferences = BackupPreferences(activity)
    private val connections = ServerConnection(activity)
    private val thumbCache = RemoteThumbnailCache(activity)
    private val store = BackupStore(activity)
    private val engine = BackupEngine(activity, store, thumbCache)
    private val tasks = Executors.newSingleThreadExecutor()
    private val clock = Handler(Looper.getMainLooper())
    private val colors = GalleryColors(activity)
    private var details: LinearLayout? = null
    var onOpenBackup: () -> Unit = {}
    private val statusDot = GradientDrawable().apply {
        shape = GradientDrawable.OVAL
        setSize(activity.dp(8), activity.dp(8))
    }
    val header = Button(activity).apply {
        textSize = 14f
        typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL)
        isAllCaps = false
        isSingleLine = true
        ellipsize = TextUtils.TruncateAt.END
        maxWidth = context.dp(144)
        height = context.dp(48)
        stateListAnimator = null
        setTextColor(colors.accent)
        setCompoundDrawablesRelativeWithIntrinsicBounds(statusDot, null, null, null)
        compoundDrawablePadding = context.dp(8)
        background = InsetDrawable(ripple(colors.selected, context.dp(20), colors.accent),
            0, context.dp(6), 0, context.dp(6))
        setPadding(context.dp(14), 0, context.dp(14), 0)
        setOnClickListener { (details?.parent as? ScrollView)?.smoothScrollTo(0, 0) ?: onOpenBackup() }
    }

    var onChanged: (() -> Unit)? = null
    var onMediaRestored: (() -> Unit)? = null
    private var media = emptyList<LocalMedia>()
    private var records = mutableMapOf<String, BackupRecord>()
    private var knownLocations = emptyList<StorageLocation>()
    private var knownFolders = emptyList<AuthorizedFolder>()
    private var cachedReplicasByHash = emptyMap<String, List<com.pocketdrive.mobile.backup.RemoteReplica>>()
    private var cachedLibraryManifest = emptyList<RemoteMedia>()
    private var lastProgressRefresh = 0L
    private var activeScopeLabel: String? = null
    @Volatile private var session: ConnectedServer? = null
    internal val mapSession get() = session
    internal val mapStore get() = store
    internal val mapViewer get() = library
    internal val mapCache get() = thumbCache
    @Volatile private var active = false
    @Volatile private var closed = false
    private var statusMessage = ""
        set(value) {
            if (value.isNotBlank() && value != field && active && details == null) {
                Toast.makeText(activity, value, Toast.LENGTH_LONG).show()
            }
            field = value
        }
    private var busy = false
    private var recoveryPending = false
    private var liveSnapshot: TransferSnapshot = TransferSessionHub.snapshot
    private var lastObservedPhase: TransferSessionPhase = liveSnapshot.phase
    private var permissionAction: (() -> Unit)? = null
    private var deleteCandidates = emptyList<LocalMedia>()
    private val transferListener: (TransferSnapshot) -> Unit = { snap ->
        ui {
            val prevPhase = lastObservedPhase
            val prevCompleted = liveSnapshot.completedFiles
            liveSnapshot = snap
            lastObservedPhase = snap.phase
            val now = android.os.SystemClock.elapsedRealtime()
            val phaseChanged = snap.phase != prevPhase
            val fileCompleted = snap.completedFiles != prevCompleted
            if (phaseChanged || fileCompleted || !snap.isRunning || now - lastProgressRefresh >= 350) {
                lastProgressRefresh = now
                redraw()
            }
            if (phaseChanged || fileCompleted) {
                reloadCachedRecordsAsync()
            }
        }
    }
    private val library = RemoteLibrary(
        activity = activity,
        store = store,
        diskCache = thumbCache,
        work = { action -> submit(action = action) },
        onDeleteRequested = { item -> requestDeleteLibraryItem(item) },
        onMarkMissing = { serverId, locationId, replicaId ->
            engine.markReplicaMissing(serverId, locationId, replicaId)
            publish(cachedDestination(), media)
        },
        onRestored = {
            onMediaRestored?.invoke()
            publish(cachedDestination(), engine.catalog.scan())
        },
    )
    private val tick = object : Runnable {
        override fun run() {
            if (active) refresh()
            if (!closed) clock.postDelayed(this, if (session == null) 30_000L else 120_000L)
        }
    }
    private val mediaChanged = Runnable { if (active) refresh() }
    private val observer = object : ContentObserver(clock) {
        override fun onChange(selfChange: Boolean) {
            clock.removeCallbacks(mediaChanged)
            clock.postDelayed(mediaChanged, 1_000)
        }
    }

    fun start() {
        activity.contentResolver.registerContentObserver(MediaStore.Files.getContentUri("external"), true, observer)
        TransferSessionHub.addListener(transferListener)
        redraw()
        submit {
            val local = engine.catalog.scan()
            store.index(local)
            seedLegacyLocationIfNeeded()
            val serverId = preferences.server
            val cached = cachedDestination()?.let(store::records).orEmpty()
            val locs = if (serverId.isNotBlank()) store.locations(serverId) else emptyList()
            val flds = if (serverId.isNotBlank()) store.folders(serverId) else emptyList()
            val reps = if (serverId.isNotBlank()) store.allReplicas(serverId).groupBy { it.sha256 } else emptyMap()
            val lib = if (serverId.isNotBlank()) store.allLibraryManifest(serverId) else emptyList()
            ui {
                media = local
                records = cached.toMutableMap()
                knownLocations = locs
                knownFolders = flds
                cachedReplicasByHash = reps
                cachedLibraryManifest = lib
                redraw()
                onChanged?.invoke()
                refresh()
            }
        }
        clock.postDelayed(tick, 30_000L)
    }

    fun resume() {
        active = true
        if (!busy && preferences.lastConnection > 0) refresh()
    }

    fun stop() { active = false }

    fun close() {
        closed = true
        active = false
        TransferSessionHub.removeListener(transferListener)
        clock.removeCallbacksAndMessages(null)
        activity.contentResolver.unregisterContentObserver(observer)
        tasks.execute { store.close() }
        tasks.shutdown()
    }

    fun status(key: String): String = displayStatus(records[key])

    fun canBackup(): Boolean = session?.storage?.optBoolean("available") == true

    fun canDeleteBackup(item: LocalMedia): Boolean = session != null && hasNonDeletedBackup(item)

    fun hasNonDeletedBackup(item: LocalMedia): Boolean {
        val record = records[item.key]
        if (record?.remoteId != null && cachedLibraryManifest.any { it.id == record.remoteId }) return true
        val hash = record?.hash ?: return false
        return cachedLibraryManifest.any { it.hash == hash && it.size == item.size }
    }

    fun isBackingUp(): Boolean = liveSnapshot.isRunning

    fun activeProgressSummary(): String? {
        if (!liveSnapshot.isRunning && liveSnapshot.phase != TransferSessionPhase.PAUSED) return null
        val prefix = liveSnapshot.scopeLabel ?: activeScopeLabel ?: "Backing up"
        val filePart = liveSnapshot.currentFileName?.let {
            if (liveSnapshot.currentFileSize > 0L) " · $it (${bytes(liveSnapshot.currentBytes)} / ${bytes(liveSnapshot.currentFileSize)})"
            else " · $it"
        }.orEmpty()
        val countPart = if (liveSnapshot.totalFiles > 0) " (${liveSnapshot.completedFiles}/${liveSnapshot.totalFiles})" else ""
        val statePart = when (liveSnapshot.phase) {
            TransferSessionPhase.WAITING_FOR_NETWORK -> " · Waiting for Wi-Fi"
            TransferSessionPhase.WAITING_FOR_SERVER -> " · Waiting for PC"
            TransferSessionPhase.RETRYING -> " · Retrying"
            TransferSessionPhase.VERIFYING -> " · Verifying SHA-256"
            TransferSessionPhase.PAUSED -> " · Paused"
            else -> ""
        }
        return "$prefix$countPart$filePart$statePart"
    }

    fun pendingFolderBackupKey(): String? = preferences.pendingFolderBackup

    fun folderInclusionSummary(): String {
        val allKeys = media.mapTo(linkedSetOf()) { it.albumKey }
        if (allKeys.isEmpty()) return "No folders detected yet"
        val excluded = preferences.excludedAlbums(allKeys).size
        val included = allKeys.size - excluded
        return if (excluded == 0) "$included of ${allKeys.size} folders included"
        else "$included of ${allKeys.size} folders included · $excluded excluded"
    }

    fun cancelBackup() {
        activeScopeLabel = null
        BackupTransferService.cancel(activity)
        redraw()
        onChanged?.invoke()
    }

    fun status(item: LocalMedia): String {
        val record = records[item.key]
        if (record != null && record.signature != item.signature()) {
            return if (record.remoteId != null) "modified" else "not_backed_up"
        }
        return displayStatus(record)
    }

    private fun displayStatus(record: BackupRecord?): String =
        when {
            record?.status in setOf(BackupStatus.BACKING_UP, BackupStatus.VERIFYING) && !liveSnapshot.isRunning -> {
                if (preferences.paused) BackupStatus.PAUSED else BackupStatus.QUEUED
            }
            record != null -> record.status
            preferences.server.isBlank() -> "unknown"
            else -> "not_backed_up"
        }

    fun backupDetails(mediaKey: String): String {
        val record = records[mediaKey]
        val locMap = knownLocations.associateBy { it.id }
        val connected = session != null
        val replicaLines = record?.hash?.let { cachedReplicasByHash[it] }
            ?.filter { it.state == "verified" }
            ?.map { rep ->
                val loc = locMap[rep.locationId]
                val statusText = when {
                    loc == null -> "Offline"
                    connected && loc.available -> "Available"
                    else -> "${loc.healthLabel()} (Offline)"
                }
                "Location  ${loc?.friendlyMount() ?: rep.locationId.take(8)} · $statusText"
            }.orEmpty()
        val fallbackDest = if (replicaLines.isEmpty()) {
            preferences.storage?.optString("name")?.takeIf { it.isNotBlank() }?.let { "Destination  $it" }
        } else null
        return (replicaLines + listOfNotNull(
            fallbackDest,
            record?.backedAt?.takeIf { it > 0 }?.let { "Last backup  ${date(it)}" },
            record?.verifiedAt?.takeIf { it > 0 }?.let { "Last verified  ${date(it)}" },
            record?.error?.let { "Backup error  $it" },
        )).joinToString("\n")
    }

    fun albumEnabled(album: String) = preferences.albumEnabled(album)

    fun setAlbumEnabled(album: String, enabled: Boolean) {
        preferences.setAlbumEnabled(album, enabled)
        redraw()
        onChanged?.invoke()
    }

    fun backupNow() = withOriginalPermission {
        val current = session?.takeIf { it.storage.optBoolean("available") }
        if (current == null) {
            statusMessage = "Connect to an available backup destination."
            redraw()
            return@withOriginalPermission
        }
        val candidates = media.map {
            BackupCandidate(it.key, it.albumKey, it.album, it.size, status(it))
        }
        val eligible = BackupSelectionPolicy.eligibleForBackupNow(candidates, preferences::albumEnabled)
        if (eligible.isEmpty()) {
            val excludedCount = preferences.excludedAlbums(media.mapTo(linkedSetOf()) { it.albumKey }).size
            val msg = if (excludedCount > 0) {
                "No pending items in included folders ($excludedCount folder(s) currently excluded)."
            } else {
                "All items in included folders are already backed up."
            }
            AlertDialog.Builder(activity).setTitle("Back up now").setMessage(msg)
                .setPositiveButton("OK", null).show()
            return@withOriginalPermission
        }
        runScopedBackup(
            current = current,
            targetKeys = eligible.toSet(),
            label = "Backing up included folders",
            folderKey = null,
        )
    }

    fun backupFolder(albumKey: String, albumName: String, folderItems: List<LocalMedia>) {
        val candidates = folderItems.map {
            BackupCandidate(it.key, it.albumKey, it.album, it.size, status(it))
        }
        when (val plan = BackupSelectionPolicy.planFolderBackup(albumKey, albumName, candidates, preferences::albumEnabled)) {
            is FolderBackupPlan.Excluded -> {
                AlertDialog.Builder(activity)
                    .setTitle("Folder Excluded from Backup")
                    .setMessage(
                        "${plan.albumName} is currently excluded from backup. " +
                            "Include this folder in backup settings before starting a folder backup.\n\n" +
                            "Existing backups are preserved regardless of this setting.",
                    )
                    .setNegativeButton("Cancel", null)
                    .setPositiveButton("Include Folder") { _, _ ->
                        setAlbumEnabled(albumKey, true)
                        backupFolder(albumKey, albumName, folderItems)
                    }
                    .show()
            }
            is FolderBackupPlan.Ready -> {
                val current = session?.takeIf { it.storage.optBoolean("available") }
                if (current == null) {
                    AlertDialog.Builder(activity)
                        .setTitle("Backup storage disconnected")
                        .setMessage("Connect to your Windows PC with an available backup drive before backing up ${plan.albumName}.")
                        .setPositiveButton("OK", null).show()
                    return
                }
                if (plan.pendingKeys.isEmpty()) {
                    AlertDialog.Builder(activity)
                        .setTitle(plan.albumName)
                        .setMessage("All ${plan.totalCount} item(s) in ${plan.albumName} are already backed up.")
                        .setPositiveButton("OK", null).show()
                    return
                }
                val offlineNote = if (plan.offlineCount > 0) "\n${plan.offlineCount} already backed up on an offline drive." else ""
                val destName = current.storage.optString("name", "Windows backup drive")
                val actionLabel = if (preferences.pendingFolderBackup == albumKey) "Resume Backup" else "Start Backup"
                AlertDialog.Builder(activity)
                    .setTitle("Back up ${plan.albumName}?")
                    .setMessage(
                        "Folder: ${plan.albumName}\n" +
                            "Total items: ${plan.totalCount}\n" +
                            "Already backed up: ${plan.backedUpCount}$offlineNote\n" +
                            "To back up now: ${plan.pendingKeys.size} (${bytes(plan.pendingBytes)})\n" +
                            "Destination: $destName\n\n" +
                            "Uses resumable transfers and SHA-256 deduplication.",
                    )
                    .setNegativeButton("Cancel", null)
                    .setPositiveButton(actionLabel) { _, _ ->
                        withOriginalPermission {
                            runScopedBackup(
                                current = current,
                                targetKeys = plan.pendingKeys.toSet(),
                                label = "Backing up folder: ${plan.albumName}",
                                folderKey = albumKey,
                            )
                        }
                    }
                    .show()
            }
        }
    }

    fun backupSelected(items: List<LocalMedia>, onStarted: () -> Unit) {
        if (items.isEmpty()) return
        val candidates = items.map { BackupCandidate(it.key, it.albumKey, it.album, it.size, status(it)) }
        val validation = BackupSelectionPolicy.validateBulkBackup(candidates, preferences::albumEnabled)
        if (validation.excludedFolders.isNotEmpty()) {
            val names = validation.excludedFolders.joinToString(", ") { it.second }
            AlertDialog.Builder(activity)
                .setTitle("Excluded Folder Selected")
                .setMessage(
                    "Selected items belong to excluded folder(s): $names.\n\n" +
                        "Include the folder(s) first before backing up their media.",
                )
                .setNegativeButton("Cancel", null)
                .setPositiveButton("Include Folder(s)") { _, _ ->
                    validation.excludedFolders.forEach { (key, _) -> preferences.setAlbumEnabled(key, true) }
                    redraw()
                    onChanged?.invoke()
                    backupSelected(items, onStarted)
                }
                .show()
            return
        }
        val current = session?.takeIf { it.storage.optBoolean("available") }
        if (current == null) {
            statusMessage = "Connect to an available backup destination."
            redraw()
            return
        }
        if (validation.eligibleKeys.isEmpty()) {
            AlertDialog.Builder(activity).setTitle("Back up selected")
                .setMessage("All selected items are already backed up to the active destination.")
                .setPositiveButton("OK", null).show()
            onStarted()
            return
        }
        withOriginalPermission {
            runScopedBackup(
                current = current,
                targetKeys = validation.eligibleKeys.toSet(),
                label = "Backing up ${validation.eligibleKeys.size} selected item(s)",
                folderKey = null,
                allowOfflineCopies = true,
            )
            onStarted()
        }
    }

    fun backup(keys: Collection<String>) = withOriginalPermission {
        val current = session?.takeIf { it.storage.optBoolean("available") }
        if (current == null) {
            statusMessage = "Connect to an available backup destination."
            redraw()
            return@withOriginalPermission
        }
        runScopedBackup(current, keys.toSet(), "Backing up selected items", folderKey = null, allowOfflineCopies = true)
    }

    private fun runScopedBackup(
        current: ConnectedServer,
        targetKeys: Set<String>,
        label: String,
        folderKey: String?,
        allowOfflineCopies: Boolean = false,
    ) {
        requestNotificationsIfNeeded()
        submit {
            val target = engine.destination(current)
            val shouldUpload = BackupEngine.operations.withLock {
                check(session?.trusted == current.trusted && cachedDestination() == target) {
                    activity.getString(R.string.backup_recovery_changed)
                }
                val local = engine.catalog.scan()
                // Hash candidates against the authorized manifest first, including on the first
                // manual backup after granting original-media access following reinstallation.
                engine.reconcile(current,local)
                val refreshed = store.records(target)
                val eligible = local.filter {
                    val state = refreshed[it.key]?.takeIf { row -> row.signature==it.signature() }?.status
                    it.key in targetKeys && (folderKey == null || it.albumKey == folderKey) &&
                        preferences.albumEnabled(it.albumKey) && state != BackupStatus.BACKED_UP &&
                        (allowOfflineCopies || state != BackupStatus.BACKED_UP_OFFLINE)
                }
                if (eligible.isNotEmpty()) {
                    engine.queue(target,eligible)
                    preferences.paused = false
                    preferences.pendingFolderBackup = folderKey
                    preferences.pendingScopeKeys = eligible.mapTo(linkedSetOf()) { it.key }
                    preferences.pendingScopeLabel = label
                }
                publish(target, local)
                eligible.isNotEmpty()
            }
            ui {
                if (shouldUpload) {
                    activeScopeLabel = label
                    BackupTransferService.start(activity)
                } else statusMessage = activity.getString(R.string.backup_nothing_pending)
                redraw()
                onChanged?.invoke()
            }
        }
    }

    fun requestDeleteBackups(items: List<LocalMedia>, onDone: () -> Unit = {}) {
        if (items.isEmpty()) return
        val current = session
        if (current == null) {
            AlertDialog.Builder(activity)
                .setTitle("Cannot Delete Backups Offline")
                .setMessage("Connect to your Windows PC to delete backup copies. No backups or Android originals were modified.")
                .setPositiveButton("OK", null).show()
            return
        }
        val serverId = current.trusted.id
        submit {
            val manifest = store.allLibraryManifest(serverId)
            val locMap = store.locations(serverId).associateBy { it.id }
            val descriptors = items.map { item ->
                val rec = records[item.key]
                val matching = manifest.filter { rep ->
                    (rec?.remoteId != null && rep.id == rec.remoteId) ||
                        (rec?.hash != null && rep.hash == rec.hash && rep.size == item.size)
                }
                DeletableItemDescriptor(item.key, hasLocalOriginal = true, replicas = matching)
            }
            val plan = BackupDeletionPlanner.plan(descriptors, locMap, serverConnected = true)
            ui { showDeleteConfirmation(current, plan, onDone) }
        }
    }

    fun requestDeleteLibraryItem(item: OfflineLibraryItem) {
        val current = session
        if (current == null) {
            AlertDialog.Builder(activity)
                .setTitle("Cannot Delete Backups Offline")
                .setMessage(OfflineLibraryModel.DISCONNECTED_MESSAGE)
                .setPositiveButton("OK", null).show()
            return
        }
        val serverId = current.trusted.id
        submit {
            val locMap = store.locations(serverId).associateBy { it.id }
            val descriptor = DeletableItemDescriptor(
                itemKey = item.assetId,
                hasLocalOriginal = item.isLocalOnAndroid,
                replicas = item.replicas.map { it.media },
            )
            val plan = BackupDeletionPlanner.plan(listOf(descriptor), locMap, serverConnected = true)
            ui { showDeleteConfirmation(current, plan) {} }
        }
    }

    private fun showDeleteConfirmation(
        current: ConnectedServer,
        plan: com.pocketdrive.mobile.backup.DeletionScopePlan,
        onDone: () -> Unit,
    ) {
        if (plan.buckets.isEmpty()) {
            AlertDialog.Builder(activity)
                .setTitle("No Backups Found")
                .setMessage("None of the selected items have a backed-up copy on Windows storage.")
                .setPositiveButton("OK", null).show()
            return
        }

        val body = column()
        val intro = buildString {
            append("This action deletes ONLY the selected backup copies from Windows storage.\n")
            append("Original photos and videos on this Android device will NOT be deleted.")
            if (plan.unbackedSelectedCount > 0) {
                append("\n\n${plan.unbackedSelectedCount} selected item(s) have no Windows backup and will be skipped.")
            }
            if (plan.backupOnlyCount > 0) {
                append("\n\nWARNING: ${plan.backupOnlyCount} item(s) no longer exist on Android. Deleting their only backup may permanently remove access to them.")
            }
            if (plan.buckets.size > 1) {
                append("\n\nChoose which Windows storage location(s) to delete from. Unchecked locations will keep their backup copies.")
            }
        }
        body.addView(label(intro, 13f))

        val selectedLocations = linkedSetOf<String>()
        for (bucket in plan.buckets) {
            val cb = CheckBox(activity).apply {
                val stateNote = if (bucket.available) "${bucket.itemCount} copy/copies · ${bytes(bucket.totalBytes)}"
                else "${bucket.healthLabel} — reconnect to delete (${bucket.itemCount} copy/copies)"
                text = "${bucket.friendlyMount}\n$stateNote"
                isEnabled = bucket.available
                isChecked = bucket.available && plan.buckets.count { it.available } == 1
                if (isChecked) selectedLocations.add(bucket.locationId)
                setOnCheckedChangeListener { _, checked ->
                    if (checked) selectedLocations.add(bucket.locationId)
                    else selectedLocations.remove(bucket.locationId)
                }
            }
            body.addView(cb)
        }

        val dialog = AlertDialog.Builder(activity)
            .setTitle("Delete Backup Copies?")
            .setView(ScrollView(activity).apply { addView(body) })
            .setNegativeButton("Cancel", null)
            .setPositiveButton("Delete Backup", null)
            .create()

        dialog.setOnShowListener {
            val positive = dialog.getButton(AlertDialog.BUTTON_POSITIVE)
            if (!plan.hasAvailableTarget) {
                positive.isEnabled = false
                body.addView(label("No selected storage location is currently connected. Reconnect the backup drive to delete these backups.", 13f))
            }
            positive.setOnClickListener {
                val targets = plan.targetsForLocations(selectedLocations)
                if (targets.isEmpty()) {
                    statusMessage = "Select at least one connected storage location to delete from."
                    redraw()
                    return@setOnClickListener
                }
                dialog.dismiss()
                executeBackupDeletion(current, targets, plan.hasUnselectedBackupLocation(selectedLocations), onDone)
            }
        }
        dialog.show()
    }

    private fun executeBackupDeletion(
        current: ConnectedServer,
        targets: List<Pair<String, String>>,
        keptOtherLocations: Boolean,
        onDone: () -> Unit,
    ) {
        submit {
            val result: BackupDeleteResult = BackupEngine.operations.withLock {
                engine.deleteBackups(current, targets)
            }
            val local = engine.catalog.scan()
            val target = engine.destination(current)
            runCatching {
                BackupEngine.operations.withLock { engine.reconcile(current, local) }
            }
            publish(target, local)
            ui {
                val sharedCount = result.results.count { it.sharedFilePreserved }
                val message = buildString {
                    append("Deleted: ${result.deletedCount}")
                    if (result.unavailableCount > 0) append("\nUnavailable (drive disconnected, NOT deleted): ${result.unavailableCount}")
                    if (result.conflictCount > 0) append("\nSkipped (copy in progress): ${result.conflictCount}")
                    if (result.notFoundCount > 0) append("\nNot found / not authorized: ${result.notFoundCount}")
                    if (result.failedCount > 0) append("\nFailed: ${result.failedCount}")
                    if (sharedCount > 0) append("\n\n$sharedCount deduplicated file(s) were preserved on disk because another backup still shares them.")
                    if (keptOtherLocations) append("\nBackup copies on unselected storage locations were kept.")
                    append("\nOriginal photos and videos on Android were not touched.")
                }
                AlertDialog.Builder(activity)
                    .setTitle(if (result.failedCount + result.unavailableCount + result.conflictCount == 0) "Backup Deleted" else "Backup Delete Summary")
                    .setMessage(message)
                    .setPositiveButton("OK", null)
                    .show()
                onDone()
            }
        }
    }

    fun dashboard(): View = object : ScrollView(activity) {
        init {
            details = column().also { addView(it) }
            drawDashboard()
        }

        override fun onDetachedFromWindow() {
            if (details?.parent === this) details = null
            super.onDetachedFromWindow()
        }
    }

    fun settings(): View = column().apply {
        background = rounded(colors.card, activity.dp(20))
        addView(Switch(activity).apply {
            minHeight = context.dp(52)
            switchPadding = context.dp(12)
            setTextColor(colors.text)
            text = "Automatic backup"
            isChecked = preferences.automatic
            setOnCheckedChangeListener { _, enabled ->
                fun change() {
                    preferences.automatic = enabled
                    AutomaticBackup.schedule(activity, preferences)
                    if (enabled) refresh()
                }
                if (enabled) withOriginalPermission(::change) else change()
            }
        })
        addView(Switch(activity).apply {
            minHeight = context.dp(52)
            switchPadding = context.dp(12)
            setTextColor(colors.text)
            text = "Automatic backup only while charging"
            isChecked = preferences.charging
            setOnCheckedChangeListener { _, enabled ->
                preferences.charging = enabled
                AutomaticBackup.schedule(activity, preferences)
            }
        })
        addView(button("Folder backup settings") { chooseAlbums() })
    }

    fun onPermissionResult(requestCode: Int, grantResults: IntArray): Boolean {
        if (requestCode == NOTIFICATION_PERMISSION) {
            redraw()
            return true
        }
        if (requestCode != ORIGINAL_PERMISSION) return false
        val action = permissionAction
        permissionAction = null
        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) action?.invoke()
        else {
            statusMessage = "Media location access allows PocketDrive to preserve original bytes and metadata."
            redraw()
        }
        return true
    }

    fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?): Boolean {
        if (requestCode == DELETE_REQUEST) {
            if (resultCode == Activity.RESULT_OK) refresh()
            return true
        }
        val scan = IntentIntegrator.parseActivityResult(requestCode, resultCode, data) ?: return false
        if (scan.contents == null) return true
        try {
            val qr = PairingQr.parse(scan.contents)
            if (qr.recovery) confirmRecovery(qr) else refresh(qr)
        } catch (_: JSONException) {
            statusMessage = "This is not a PocketDrive pairing QR code."
            redraw()
        } catch (error: IllegalArgumentException) {
            statusMessage = error.message ?: "The PocketDrive QR code is invalid."
            redraw()
        }
        return true
    }

    private fun scanCode() {
        IntentIntegrator(activity).setCaptureActivity(QrScannerActivity::class.java)
            .setDesiredBarcodeFormats(IntentIntegrator.QR_CODE).setPrompt("Scan the QR code shown on Windows")
            .setBeepEnabled(false).setOrientationLocked(true).initiateScan()
    }

    private fun confirmRecovery(qr: PairingQr) {
        // The scanner returns before onResume. Hold off automatic reconnection while deciding.
        recoveryPending = true
        AlertDialog.Builder(activity)
            .setTitle(R.string.backup_recovery_title)
            .setMessage(activity.getString(R.string.backup_recovery_confirm,qr.name))
            .setNegativeButton(android.R.string.cancel) { _, _ -> recoveryPending = false }
            .setOnCancelListener { recoveryPending = false }
            .setPositiveButton(R.string.backup_recovery_continue) { _, _ -> recover(qr) }.show()
    }

    private fun clearPreviousPairing() {
        session = null
        ui {
            records.clear()
            knownLocations = emptyList()
            knownFolders = emptyList()
            cachedLibraryManifest = emptyList()
            cachedReplicasByHash = emptyMap()
            statusMessage = activity.getString(if (originalPermission()) R.string.backup_recovery_checking
                else R.string.backup_recovery_manifest)
            redraw()
            onChanged?.invoke()
        }
    }

    private fun recover(qr: PairingQr) {
        if (closed) return
        submit {
            val locked = BackupEngine.operations.tryLock()
            try {
                if (!locked || TransferSessionHub.snapshot.isRunning) {
                    ui { statusMessage = activity.getString(R.string.backup_recovery_busy) }
                    return@submit
                }
                ui { statusMessage = activity.getString(R.string.backup_recovery_pairing); redraw() }
                val current = connections.recoverConfirmed(qr) { sameDevice ->
                    // Rotation already took effect on the PC. Hide the previous
                    // assignment even if fetching /storage or /folders now fails.
                    clearPreviousPairing()
                    if (!sameDevice) store.upsertFolders(qr.serverId,emptyList())
                }
                preferences.connection(current.trusted.id,current.trusted.name,current.storage)
                try {
                    val local = engine.catalog.scan()
                    engine.reconcile(current,local)
                    session = current
                    publish(engine.destination(current),local)
                    com.pocketdrive.mobile.places.PlaceWorker.syncSoon(activity)
                    ui {
                        val matched = local.count { status(it) in BackupStatus.DONE_STATES }
                        val folder = knownFolders.singleOrNull()
                        statusMessage = listOfNotNull(
                            folder?.let { activity.getString(R.string.backup_recovery_folder,it.profileName,it.displayName) },
                            if (!originalPermission()) activity.getString(R.string.backup_recovery_permission)
                            else if (local.isEmpty()) activity.getString(R.string.backup_recovery_no_media)
                            else activity.getString(R.string.backup_recovery_result,matched,local.size),
                            if (!current.storage.optBoolean("available")) activity.getString(R.string.backup_recovery_drive) else null,
                        ).joinToString("\n")
                    }
                } catch (_: Exception) {
                    session = null
                    ui { statusMessage = activity.getString(R.string.backup_recovery_retry) }
                }
            } finally {
                if (locked) BackupEngine.operations.unlock()
                ui { recoveryPending = false }
            }
        }
    }

    private fun refresh(qr: PairingQr? = null) {
        if (closed || recoveryPending || busy && qr == null) return
        submit {
            if (qr != null) {
                // Keep a newly issued credential and the first authorized manifest snapshot together.
                if (!BackupEngine.operations.tryLock()) {
                    ui { statusMessage = activity.getString(R.string.backup_recovery_busy) }
                    return@submit
                }
                try { refreshSession(qr) } finally { BackupEngine.operations.unlock() }
            } else refreshSession(null)
        }
    }

    private fun refreshSession(qr: PairingQr?) {
        val local = engine.catalog.scan()
        if (qr == null && connections.last() == null) {
            ui { media = local; redraw() }
            return
        }
        val current = try {
            connections.connect(qr)
        } catch (error: Exception) {
            session = null
            publish(cachedDestination(), local)
            throw error
        }
        if (qr != null) clearPreviousPairing()
        preferences.connection(current.trusted.id, current.trusted.name, current.storage)
        val target = engine.destination(current)
        var shouldStartService = false
        val locked = BackupEngine.operations.tryLock()
        if (locked) {
            try {
                engine.reconcile(current, local)
                com.pocketdrive.mobile.places.PlaceWorker.syncSoon(activity)
                if (current.storage.optBoolean("available") && !preferences.paused) {
                    if (preferences.automatic && originalPermission() && AutomaticBackup.chargingAllowed(activity, preferences)) {
                        val saved = store.records(target)
                        val candidates = local.map {
                            BackupCandidate(it.key, it.albumKey, it.album, it.size, saved[it.key]?.status ?: "not_backed_up")
                        }
                        val autoKeys = BackupSelectionPolicy.eligibleForAutomaticBackup(candidates, preferences::albumEnabled).toSet()
                        engine.queue(target, local.filter { it.key in autoKeys }, automatic = true)
                    }
                    shouldStartService = store.hasPendingTransfers(target)
                }
            } finally {
                BackupEngine.operations.unlock()
            }
        }
        session = current
        publish(target, local)
        if (qr != null) ui { statusMessage = "" }
        if (shouldStartService && !liveSnapshot.isRunning && originalPermission()) {
            ui {
                if (active) {
                    BackupTransferService.start(activity)
                } else {
                    BackupResumeWorker.enqueue(activity)
                }
            }
        }
    }

    private fun reloadCachedRecordsAsync() {
        if (closed) return
        val target = cachedDestination() ?: return
        tasks.execute {
            if (closed) return@execute
            val updated = store.records(target)
            val serverId = target.server
            val locs = if (serverId.isNotBlank()) store.locations(serverId) else emptyList()
            val flds = if (serverId.isNotBlank()) store.folders(serverId) else emptyList()
            val reps = if (serverId.isNotBlank()) store.allReplicas(serverId).groupBy { it.sha256 } else emptyMap()
            val lib = if (serverId.isNotBlank()) store.allLibraryManifest(serverId) else emptyList()
            ui {
                records = updated.toMutableMap()
                knownLocations = locs
                knownFolders = flds
                cachedReplicasByHash = reps
                cachedLibraryManifest = lib
                redraw()
                onChanged?.invoke()
            }
        }
    }

    private fun publish(target: Destination?, local: List<LocalMedia>) {
        val updated = target?.let(store::records).orEmpty()
        val serverId = target?.server ?: preferences.server
        val locs = if (serverId.isNotBlank()) store.locations(serverId) else emptyList()
        val flds = if (serverId.isNotBlank()) store.folders(serverId) else emptyList()
        val reps = if (serverId.isNotBlank()) store.allReplicas(serverId).groupBy { it.sha256 } else emptyMap()
        val lib = if (serverId.isNotBlank()) store.allLibraryManifest(serverId) else emptyList()
        ui {
            media = local
            records = updated.toMutableMap()
            knownLocations = locs
            knownFolders = flds
            cachedReplicasByHash = reps
            cachedLibraryManifest = lib
            redraw()
            onChanged?.invoke()
        }
    }

    private fun seedLegacyLocationIfNeeded() {
        val serverId = preferences.server.takeIf { it.isNotBlank() } ?: return
        val storageJson = preferences.storage ?: return
        val locId = storageJson.optString("id").takeIf { it.isNotBlank() } ?: return
        val existing = store.locations(serverId).firstOrNull { it.id == locId }
        if (existing == null || existing.name.startsWith("Previous destination (")) {
            store.upsertSingleLocation(StorageLocation.fromStorageJson(serverId, storageJson, selected = true))
        }
    }

    private fun submit(action: () -> Unit) {
        if (closed) return
        busy = true
        statusMessage = ""
        redraw()
        tasks.execute {
            try {
                action()
            } catch (error: Exception) {
                ui { statusMessage = error.message ?: "PocketDrive could not finish the operation." }
            } finally {
                ui { busy = false; redraw() }
            }
        }
    }

    private fun redraw() {
        val connected = session
        val available = connected?.storage?.optBoolean("available") == true
        header.text = when {
            recoveryPending -> "Checking…"
            liveSnapshot.isRunning -> "Backup ${liveSnapshot.progressPercent()}%"
            connected == null && preferences.lastConnection == 0L -> "Connect"
            connected == null -> "Offline"
            !available -> "Drive offline"
            else -> "Connected"
        }
        statusDot.setColor(when {
            available -> if (colors.dark) 0xFF68DDB1.toInt() else 0xFF0B7857.toInt()
            connected != null -> if (colors.dark) 0xFFFFC875.toInt() else 0xFFA94C10.toInt()
            else -> colors.accent
        })
        header.contentDescription = "${header.text}. Open backup and connection details"
        drawDashboard()
    }

    private fun connectionCard() = card().apply {
        val connected = session
        val unpaired = connected == null && preferences.lastConnection == 0L
        addView(heading(when {
            unpaired -> "Connect your PC"
            connected == null -> "PC offline"
            else -> "Connected to ${connected.trusted.name}"
        }))
        addView(label(when {
            unpaired -> "Join the same Wi-Fi or hotspot, then scan the code shown in PocketDrive on Windows."
            connected == null -> "Last connection ${date(preferences.lastConnection)} · Cached backup status"
            !connected.storage.optBoolean("available") -> "Backup destination unavailable"
            else -> connected.storage.optString("name")
        }, 14f))
        if (recoveryPending) addView(ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
            isIndeterminate = true
        })
        if (statusMessage.isNotBlank()) addView(label(statusMessage, 14f))
        if (connected == null && !unpaired) {
            addView(button(activity.getString(R.string.backup_reconnect_pc), !busy, primary = true) { refresh() })
        }
        addView(button(activity.getString(R.string.backup_recovery_scan), !busy, primary = unpaired) { scanCode() })
        if (unpaired) addView(button(activity.getString(R.string.backup_reinstalled), !busy) {
            AlertDialog.Builder(activity)
                .setTitle(R.string.backup_recovery_title)
                .setMessage(R.string.backup_recovery_help)
                .setPositiveButton(R.string.backup_recovery_scan) { _, _ -> scanCode() }
                .setNegativeButton(android.R.string.cancel, null).show()
        })
    }

    private fun drawDashboard() {
        val page = details ?: return
        page.removeAllViews()
        val available = session?.storage?.optBoolean("available") == true
        val storage = session?.storage ?: preferences.storage
        val backedLive = media.count { status(it) == "backed_up" }
        val backedOffline = media.count { status(it) == "backed_up_offline" }
        val pendingAll = media.filter { status(it) !in setOf("backed_up", "backed_up_offline") }
        val pendingIncluded = pendingAll.filter { preferences.albumEnabled(it.albumKey) }
        val offlineIncluded = media.filter { status(it) == "backed_up_offline" && preferences.albumEnabled(it.albumKey) }
        val failed = pendingIncluded.filter { status(it) == "failed" }
        val videos = media.count { it.isVideo }
        page.addView(heading("Backup", 26f))
        val connection = connectionCard()
        page.addView(connection)
        if (session!=null && !originalPermission()) {
            connection.addView(label(activity.getString(R.string.backup_recovery_permission),14f))
            connection.addView(button(activity.getString(R.string.backup_recovery_allow), !busy) {
                withOriginalPermission { refresh() }
            })
        }
        val summary = card()
        page.addView(summary)
        summary.addView(heading("Your library"))
        if (knownFolders.isNotEmpty()) {
            val f = knownFolders.first()
            summary.addView(label("Folder: ${f.profileName} / ${f.displayName}", 14f))
        }
        summary.addView(label("${media.size - videos} photos · $videos videos"))
        if (media.isNotEmpty()) {
            summary.addView(LinearLayout(activity).apply {
                background = rounded(colors.inset, context.dp(14))
                setPadding(0, context.dp(10), 0, context.dp(10))
                fun metric(count: Int, title: String) {
                    addView(LinearLayout(activity).apply {
                        orientation = LinearLayout.VERTICAL
                        addView(label(count.toString(), 20f).apply {
                            gravity = android.view.Gravity.CENTER
                            setTextColor(colors.accent)
                            typeface = Typeface.DEFAULT_BOLD
                        })
                        addView(label(title, 12f).apply { gravity = android.view.Gravity.CENTER })
                    }, LinearLayout.LayoutParams(0, -2, 1f))
                }
                metric(backedLive, "Backed up")
                metric(backedOffline, "Backed up\ndrive offline")
                metric(pendingIncluded.size, "Pending")
            })
            summary.addView(label("${bytes(pendingIncluded.sumOf { it.size })} pending in included folders", 14f))
            val skipped = pendingAll.size - pendingIncluded.size
            if (skipped > 0 || failed.isNotEmpty()) {
                summary.addView(label("${failed.size} failed · $skipped skipped (excluded)", 14f))
            }
            summary.addView(label(folderInclusionSummary(), 14f))
        }
        val lastBackup = records.values.maxOfOrNull { it.backedAt } ?: 0L
        if (lastBackup > 0L) summary.addView(label("Last backup ${date(lastBackup)}", 14f))
        storage?.let {
            val free = if (it.has("freeBytes") && !it.isNull("freeBytes")) it.optLong("freeBytes") else null
            val cap = if (it.has("capacityBytes") && !it.isNull("capacityBytes")) it.optLong("capacityBytes") else null
            summary.addView(label("${it.optString("name")}\n${BackupStatusRollup.formatCapacity(free, cap, available, ::bytes)}"))
        }
        if (knownLocations.isNotEmpty()) {
            val locLines = knownLocations.joinToString("\n") { loc ->
                val stateLabel = if (session != null) loc.healthLabel() else "${loc.healthLabel()} (Offline)"
                val activeTag = if (loc.isSelected) " [Active]" else ""
                "• ${loc.friendlyMount()}$activeTag — $stateLabel"
            }
            summary.addView(label("Known storage locations:\n$locLines", 13f))
        }
        val container = card()
        page.addView(container)
        container.addView(heading("Transfers"))
        if (liveSnapshot.isRunning || liveSnapshot.phase == TransferSessionPhase.PAUSED) {
            val prefix = liveSnapshot.scopeLabel ?: activeScopeLabel ?: "Backing up"
            val name = liveSnapshot.currentFileName?.let { " · $it" }.orEmpty()
            val countText = if (liveSnapshot.totalFiles > 0) " (${liveSnapshot.completedFiles}/${liveSnapshot.totalFiles})" else ""
            container.addView(label("$prefix$countText$name", 13f))
            container.addView(ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
                max = 1000
                isIndeterminate = liveSnapshot.isWaiting || liveSnapshot.phase == TransferSessionPhase.VERIFYING
                if (!isIndeterminate) {
                    progress = if (liveSnapshot.currentFileSize > 0L) {
                        (liveSnapshot.currentBytes * max / liveSnapshot.currentFileSize).toInt().coerceIn(0, max)
                    } else liveSnapshot.progressPercent()
                }
            })
            val remaining = pendingAll.sumOf { item ->
                val row = records[item.key]
                if (row?.status in BackupStatus.PENDING_QUEUE_STATES) (item.size - (row?.progress ?: 0L)).coerceAtLeast(0)
                else 0L
            }
            val speedText = if (liveSnapshot.bytesPerSecond > 0L && liveSnapshot.phase == TransferSessionPhase.UPLOADING) {
                val eta = "About ${remaining / liveSnapshot.bytesPerSecond} s for the queue"
                "${bytes(liveSnapshot.bytesPerSecond)}/s · $eta"
            } else {
                liveSnapshot.statusText ?: when (liveSnapshot.phase) {
                    TransferSessionPhase.WAITING_FOR_NETWORK -> "Waiting for Wi-Fi connection"
                    TransferSessionPhase.WAITING_FOR_SERVER -> "Waiting for Windows PC"
                    TransferSessionPhase.RETRYING -> "Reconnecting…"
                    TransferSessionPhase.VERIFYING -> "Verifying SHA-256 on Windows"
                    TransferSessionPhase.PAUSED -> "Paused · progress saved"
                    else -> "Preparing…"
                }
            }
            container.addView(label(speedText))
        }
        val hasPausedOrQueued = records.values.any { it.status in BackupStatus.PENDING_QUEUE_STATES }
        container.addView(button("Back up now (included folders)", available && !busy, primary = true) { backupNow() })
        if (offlineIncluded.isNotEmpty()) {
            container.addView(button("Copy ${offlineIncluded.size} offline-backed items to active location", available && !busy) {
                backup(offlineIncluded.map { it.key })
            })
        }
        if (liveSnapshot.isRunning || hasPausedOrQueued || preferences.paused) {
            container.addView(button("Pause backup", (liveSnapshot.isRunning || hasPausedOrQueued) && !preferences.paused) {
                BackupTransferService.pause(activity)
                redraw()
            })
            container.addView(button("Resume backup", preferences.paused || (hasPausedOrQueued && !liveSnapshot.isRunning && !busy)) {
                requestNotificationsIfNeeded()
                BackupTransferService.resume(activity)
                redraw()
            })
            container.addView(button("Cancel backup", liveSnapshot.isRunning || hasPausedOrQueued) { cancelBackup() })
        }
        if (failed.isNotEmpty()) container.addView(button("Retry failed items", available && !busy) { backup(failed.map { it.key }) })
        container.addView(button("Folder backup settings") { chooseAlbums() })
        container.addView(button(if (preferences.automatic) "Disable automatic backup" else "Enable automatic backup") {
            if (preferences.automatic) {
                preferences.automatic = false
                AutomaticBackup.schedule(activity, preferences)
                redraw()
            } else withOriginalPermission {
                preferences.automatic = true
                AutomaticBackup.schedule(activity, preferences)
                refresh()
            }
        })
        val tools = card()
        page.addView(tools)
        tools.addView(heading("Manage backups"))
        // Backup Library remains accessible offline using locally cached SQLite metadata & thumbnails.
        tools.addView(button(if (available) "Offline Backup Library" else "Offline Backup Library (offline cache)",
            !busy && preferences.server.isNotBlank()) { openLibrary() })
        // Free Up Space strictly requires live verified backups on an available destination.
        tools.addView(button("Free up space", available && !busy && backedLive > 0) { freeSpace() })

        val recent = cachedLibraryManifest.sortedByDescending { it.backedUp }.take(5)
        if (recent.isNotEmpty()) {
            val historyText = recent.joinToString("\n") {
                val locTag = it.locationName.ifBlank { it.locationId.take(8) }
                "• ${it.name} (${bytes(it.size)}) · ${it.state} · $locTag · ${date(it.backedUp)}"
            }
            tools.addView(heading("Recent backups"))
            tools.addView(label(historyText, 13f))
        }
    }

    fun chooseAlbums() {
        val grouped = media.groupBy { it.albumKey }.values.sortedBy { it.first().album }
        if (grouped.isEmpty()) {
            AlertDialog.Builder(activity).setTitle("Folder backup settings")
                .setMessage("No accessible Android media folders found yet.")
                .setPositiveButton("OK", null).show()
            return
        }
        val labels = grouped.map { items ->
            val first = items.first()
            val backed = items.count { status(it) in setOf("backed_up", "backed_up_offline") }
            val state = if (albumEnabled(first.albumKey)) "Included" else "Excluded"
            "${first.album} ($state · ${items.size} items, $backed backed up)"
        }.toTypedArray()
        val enabled = BooleanArray(grouped.size) { albumEnabled(grouped[it].first().albumKey) }
        AlertDialog.Builder(activity)
            .setTitle("Folder backup settings")
            .setMultiChoiceItems(labels, enabled) { _, which, checked -> enabled[which] = checked }
            .setPositiveButton("Save") { _, _ ->
                grouped.forEachIndexed { index, items ->
                    preferences.setAlbumEnabled(items.first().albumKey, enabled[index])
                }
                redraw()
                onChanged?.invoke()
            }
            .setNegativeButton("Cancel", null)
            .setNeutralButton("Info") { _, _ ->
                AlertDialog.Builder(activity)
                    .setTitle("About folder exclusions")
                    .setMessage(
                        "Checked folders are included in Backup Now, Backup Folder, and automatic backups.\n\n" +
                            "Unchecking a folder excludes it from future backups without deleting any existing backups. " +
                            "You can re-include a folder anytime.",
                    )
                    .setPositiveButton("OK", null).show()
            }
            .show()
    }

    private fun openLibrary() {
        val current = session
        val serverId = current?.trusted?.id ?: preferences.server.takeIf { it.isNotBlank() } ?: return
        submit {
            val activeTarget = current?.let(engine::destination) ?: cachedDestination()
            val known = activeTarget?.let(store::records).orEmpty()
            val localMedia = engine.catalog.scan()
            val localRemoteIds = localMedia.mapNotNullTo(hashSetOf()) { item ->
                known[item.key]?.takeIf {
                    it.status in setOf("backed_up", "backed_up_offline") && it.signature == item.signature()
                }?.remoteId
            }
            val localKeys = localMedia.mapTo(hashSetOf()) { it.key }
            val localHashes = store.localHashesByKey()
                .filterKeys { it in localKeys }
                .values
                .toSet()
            val manifestRows = store.allLibraryManifest(serverId)
            val locMap = store.locations(serverId).associateBy { it.id }
            val items = OfflineLibraryModel.build(
                manifestEntries = manifestRows,
                locations = locMap,
                serverConnected = current != null,
                localRemoteIds = localRemoteIds,
                localHashesAndSizes = localHashes,
                hasCachedThumbnail = thumbCache::exists,
            )
            ui { library.show(current, items) }
        }
    }

    private fun freeSpace() = withOriginalPermission {
        val current = session ?: return@withOriginalPermission
        val target = engine.destination(current)
        submit {
            val local = engine.catalog.scan()
            val known = store.records(target)
            val candidates = local.asSequence()
                .filter { known[it.key]?.status == "backed_up" && known[it.key]?.signature == it.signature() }
                .take(500).toList()
            ui {
                deleteCandidates = candidates
                if (candidates.isEmpty()) return@ui
                val names = candidates.take(20).joinToString("\n") { it.name } +
                    if (candidates.size > 20) "\nand ${candidates.size - 20} more" else ""
                AlertDialog.Builder(activity).setTitle("Free up mobile storage")
                    .setMessage("${candidates.size} files · ${bytes(candidates.sumOf { it.size })}\n$names\n\nThe Windows backup drive may hold the only remaining copy. PocketDrive will recheck each copy before requesting Android deletion.")
                    .setPositiveButton("Verify copies") { _, _ -> verifyDeletion(current, target) }
                    .setNegativeButton("Cancel", null).show()
            }
        }
    }

    private fun verifyDeletion(current: ConnectedServer, target: Destination) {
        val candidates = deleteCandidates
        submit {
            val now = connections.connect()
            require(engine.destination(now) == target && now.storage.optBoolean("available")) {
                "The expected backup destination is unavailable."
            }
            val known = store.records(target)
            val checked = now.open().use { api ->
                candidates.mapNotNull { item ->
                    val row = known[item.key] ?: return@mapNotNull null
                    val remote = row.remoteId ?: return@mapNotNull null
                    val local = engine.catalog.find(item.key) ?: return@mapNotNull null
                    if (session?.trusted?.id != current.trusted.id || local.signature() != item.signature()) return@mapNotNull null
                    val hash = engine.digest(local, fresh = true)
                    val verified = try {
                        api.verify(remote, target.id)
                    } catch (error: ApiFailure) {
                        if (error.status in setOf(404, 409)) return@mapNotNull null
                        throw error
                    }
                    val ok = verified.getString("state") == "verified" && verified.getString("sha256") == hash &&
                        verified.getLong("size") == local.size && engine.catalog.find(local.key)?.signature() == local.signature()
                    if (ok) engine.cacheLocalThumbnail(local, hash)
                    local.takeIf { ok }
                }
            }
            ui {
                if (checked.isEmpty()) {
                    statusMessage = "No copies passed verification."
                    redraw()
                } else if (android.os.Build.VERSION.SDK_INT >= 30) {
                    val selected = BooleanArray(checked.size) { true }
                    val total = bytes(checked.sumOf { it.size })
                    AlertDialog.Builder(activity).setTitle("Verified copies · $total")
                        .setMultiChoiceItems(checked.map { it.name }.toTypedArray(), selected) { _, index, delete ->
                            selected[index] = delete
                        }
                        .setPositiveButton("Delete selected local copies") { _, _ ->
                            val uris = checked.filterIndexed { index, _ -> selected[index] }.map { it.uri }
                            if (uris.isNotEmpty()) {
                                val consent = MediaStore.createDeleteRequest(activity.contentResolver, uris)
                                activity.startIntentSenderForResult(consent.intentSender, DELETE_REQUEST, null, 0, 0, 0)
                            }
                        }
                        .setNegativeButton("Cancel", null).show()
                } else {
                    statusMessage = "Batch deletion requires Android 11 or later. Use the viewer to remove individual copies."
                    redraw()
                }
            }
        }
    }

    private fun withOriginalPermission(action: () -> Unit) {
        if (originalPermission()) action()
        else {
            permissionAction = action
            activity.requestPermissions(arrayOf(Manifest.permission.ACCESS_MEDIA_LOCATION), ORIGINAL_PERMISSION)
        }
    }

    private fun requestNotificationsIfNeeded() {
        if (android.os.Build.VERSION.SDK_INT < 33) return
        if (activity.checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) return
        val uiPrefs = activity.getSharedPreferences("gallery_ui", android.content.Context.MODE_PRIVATE)
        if (uiPrefs.getBoolean("asked_notifications", false)) return
        uiPrefs.edit().putBoolean("asked_notifications", true).apply()
        activity.requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), NOTIFICATION_PERMISSION)
    }

    private fun originalPermission() = activity.checkSelfPermission(Manifest.permission.ACCESS_MEDIA_LOCATION) ==
        PackageManager.PERMISSION_GRANTED

    private fun cachedDestination(): Destination? =
        preferences.storage?.optString("id")?.takeIf { it.isNotBlank() && preferences.server.isNotBlank() }
            ?.let { Destination(preferences.server, it) }

    private fun ui(action: () -> Unit) = activity.runOnUiThread { if (!closed && !activity.isFinishing) action() }
    private fun column() = LinearLayout(activity).apply {
        orientation = LinearLayout.VERTICAL
        val pad = (14 * resources.displayMetrics.density).toInt()
        setPadding(pad, pad / 2, pad, pad / 2)
    }
    private fun card() = column().apply {
        background = rounded(colors.card, context.dp(20))
        setPadding(context.dp(16), context.dp(12), context.dp(16), context.dp(12))
        layoutParams = LinearLayout.LayoutParams(-1, -2).apply { bottomMargin = context.dp(12) }
    }

    private fun label(value: String, size: Float = 15f) = TextView(activity).apply {
        text = value
        textSize = size
        setTextColor(colors.secondary)
        setLineSpacing(0f, 1.12f)
        setPadding(0, context.dp(3), 0, context.dp(5))
    }

    private fun heading(value: String, size: Float = 19f) = label(value, size).apply {
        isAccessibilityHeading = true
        setTextColor(colors.text)
        typeface = Typeface.DEFAULT_BOLD
    }

    private fun button(title: String, enabled: Boolean = true, primary: Boolean = false, action: () -> Unit) =
        Button(activity).apply {
            text = title
            textSize = 14f
            isAllCaps = false
            isEnabled = enabled
            stateListAnimator = null
            minHeight = context.dp(52)
            val ink = if (primary && enabled) colors.onAccent else colors.accent
            val fill = if (primary && enabled) colors.accent else colors.inset
            setTextColor(if (enabled) ink else colors.secondary)
            alpha = if (enabled) 1f else 0.65f
            background = InsetDrawable(ripple(fill, context.dp(16), ink), 0, context.dp(3), 0, context.dp(3))
            setPadding(context.dp(12), context.dp(10), context.dp(12), context.dp(10))
            setOnClickListener { action() }
        }

    private fun bytes(value: Long) = Formatter.formatShortFileSize(activity, value)
    private fun date(value: Long) = if (value <= 0) "never" else DateFormat.getDateFormat(activity).format(Date(value))

    companion object {
        private const val ORIGINAL_PERMISSION = 716
        private const val DELETE_REQUEST = 717
        private const val NOTIFICATION_PERMISSION = 718
    }
}
