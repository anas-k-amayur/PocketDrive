package com.pocketdrive.mobile.backup

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.text.format.Formatter
import androidx.work.ForegroundInfo
import com.pocketdrive.mobile.MainActivity
import com.pocketdrive.mobile.R

object BackupNotification {
    const val CHANNEL_ID = "pocketdrive_backup_transfer"
    const val NOTIFICATION_ID = 4101

    const val ACTION_PAUSE = "com.pocketdrive.mobile.action.PAUSE_BACKUP"
    const val ACTION_RESUME = "com.pocketdrive.mobile.action.RESUME_BACKUP"
    const val ACTION_CANCEL = "com.pocketdrive.mobile.action.CANCEL_BACKUP"

    fun ensureChannel(context: Context) {
        val manager = context.getSystemService(NotificationManager::class.java) ?: return
        if (manager.getNotificationChannel(CHANNEL_ID) != null) return
        val channel = NotificationChannel(
            CHANNEL_ID,
            "Background backups",
            NotificationManager.IMPORTANCE_LOW,
        ).apply {
            description = "Shows progress, connection recovery, and pause/resume controls while PocketDrive backs up media."
            setShowBadge(false)
            enableVibration(false)
            setSound(null, null)
            lockscreenVisibility = Notification.VISIBILITY_PRIVATE
        }
        manager.createNotificationChannel(channel)
    }

    fun build(context: Context, snapshot: TransferSnapshot): Notification {
        ensureChannel(context)

        val title = when (snapshot.phase) {
            TransferSessionPhase.UPLOADING -> "PocketDrive is backing up"
            TransferSessionPhase.VERIFYING -> "PocketDrive is verifying backup"
            TransferSessionPhase.WAITING_FOR_NETWORK -> "Waiting for Wi-Fi connection"
            TransferSessionPhase.WAITING_FOR_SERVER -> "Waiting for Windows PC"
            TransferSessionPhase.RETRYING -> "Reconnecting to Windows PC"
            TransferSessionPhase.PAUSED -> "Backup paused"
            TransferSessionPhase.COMPLETED -> if (snapshot.errorMessage != null && snapshot.completedFiles == 0) "Backup finished with issues" else "Backup complete"
            TransferSessionPhase.FAILED -> "Backup failed"
            TransferSessionPhase.CANCELLED -> "Backup canceled"
            TransferSessionPhase.IDLE -> "PocketDrive backup"
        }

        val countPart = if (snapshot.totalFiles > 0) {
            val done = snapshot.completedFiles.coerceAtMost(snapshot.totalFiles)
            "$done/${snapshot.totalFiles}"
        } else null

        val speedPart = if (snapshot.phase == TransferSessionPhase.UPLOADING && snapshot.bytesPerSecond > 0L) {
            "${Formatter.formatShortFileSize(context, snapshot.bytesPerSecond)}/s"
        } else null

        val stateWord = when (snapshot.phase) {
            TransferSessionPhase.UPLOADING -> "Uploading"
            TransferSessionPhase.VERIFYING -> "Verifying SHA-256"
            TransferSessionPhase.WAITING_FOR_NETWORK -> "Waiting for connection"
            TransferSessionPhase.WAITING_FOR_SERVER -> "Waiting for server"
            TransferSessionPhase.RETRYING -> if (snapshot.retryAttempt > 0) "Retrying (#${snapshot.retryAttempt})" else "Retrying"
            TransferSessionPhase.PAUSED -> "Paused"
            TransferSessionPhase.COMPLETED -> snapshot.statusText ?: "Completed"
            TransferSessionPhase.FAILED -> snapshot.errorMessage ?: "Failed"
            TransferSessionPhase.CANCELLED -> "Canceled"
            TransferSessionPhase.IDLE -> ""
        }

        val shortText = listOfNotNull(
            countPart,
            snapshot.currentFileName?.takeIf { it.isNotBlank() },
            speedPart,
            stateWord.takeIf { it.isNotBlank() },
        ).joinToString(" · ").ifBlank { snapshot.statusText ?: title }

        val bigText = buildString {
            if (countPart != null) append("Files: ${snapshot.completedFiles} of ${snapshot.totalFiles}")
            snapshot.currentFileName?.takeIf { it.isNotBlank() }?.let {
                if (isNotEmpty()) append('\n')
                append("Current: $it")
                if (snapshot.currentFileSize > 0L) {
                    append(" (${Formatter.formatShortFileSize(context, snapshot.currentBytes)} / ${Formatter.formatShortFileSize(context, snapshot.currentFileSize)})")
                }
            }
            if (speedPart != null) {
                if (isNotEmpty()) append('\n')
                append("Speed: $speedPart")
            }
            val detail = when (snapshot.phase) {
                TransferSessionPhase.WAITING_FOR_NETWORK -> "Paused waiting for Wi-Fi. Will resume automatically when connected."
                TransferSessionPhase.WAITING_FOR_SERVER -> "Waiting for Windows PC or backup drive. Progress is saved and will resume automatically."
                TransferSessionPhase.RETRYING -> snapshot.errorMessage ?: "Connection interrupted. Retrying from last committed offset."
                TransferSessionPhase.PAUSED -> "Progress is saved. Tap Resume to continue."
                TransferSessionPhase.FAILED -> snapshot.errorMessage ?: stateWord
                else -> snapshot.statusText ?: stateWord
            }
            if (detail.isNotBlank()) {
                if (isNotEmpty()) append('\n')
                append(detail)
            }
        }

        val ongoing = snapshot.isRunning
        val indeterminate = snapshot.phase in setOf(
            TransferSessionPhase.VERIFYING,
            TransferSessionPhase.WAITING_FOR_NETWORK,
            TransferSessionPhase.WAITING_FOR_SERVER,
            TransferSessionPhase.RETRYING,
        ) || (snapshot.phase == TransferSessionPhase.UPLOADING && snapshot.totalFiles <= 0)

        val openAppIntent = PendingIntent.getActivity(
            context,
            0,
            Intent(context, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
            },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )

        val publicVersion = Notification.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification_pocketdrive)
            .setContentTitle(title)
            .setContentText(countPart?.let { "$it files · $stateWord" } ?: stateWord)
            .build()

        val builder = Notification.Builder(context, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_notification_pocketdrive)
            .setContentTitle(title)
            .setContentText(shortText)
            .setStyle(Notification.BigTextStyle().bigText(bigText))
            .setContentIntent(openAppIntent)
            .setOnlyAlertOnce(true)
            .setOngoing(ongoing)
            .setAutoCancel(!ongoing && snapshot.phase != TransferSessionPhase.PAUSED)
            .setCategory(if (ongoing) Notification.CATEGORY_PROGRESS else Notification.CATEGORY_STATUS)
            .setVisibility(Notification.VISIBILITY_PRIVATE)
            .setPublicVersion(publicVersion)

        if (snapshot.phase in setOf(TransferSessionPhase.UPLOADING, TransferSessionPhase.VERIFYING, TransferSessionPhase.PAUSED) &&
            snapshot.totalFiles > 0
        ) {
            builder.setProgress(1000, snapshot.progressPercent(), indeterminate)
        } else if (ongoing) {
            builder.setProgress(0, 0, true)
        } else {
            builder.setProgress(0, 0, false)
        }

        if (Build.VERSION.SDK_INT >= 31 && ongoing) {
            builder.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE)
        }

        when {
            snapshot.isRunning -> {
                builder.addAction(action(context, 1, "Pause", ACTION_PAUSE))
                builder.addAction(action(context, 2, "Cancel", ACTION_CANCEL))
            }
            snapshot.phase == TransferSessionPhase.PAUSED -> {
                builder.addAction(action(context, 3, "Resume", ACTION_RESUME))
                builder.addAction(action(context, 2, "Cancel", ACTION_CANCEL))
            }
            snapshot.phase in setOf(TransferSessionPhase.WAITING_FOR_NETWORK, TransferSessionPhase.WAITING_FOR_SERVER) -> {
                builder.addAction(action(context, 3, "Resume", ACTION_RESUME))
                builder.addAction(action(context, 2, "Cancel", ACTION_CANCEL))
            }
        }

        return builder.build()
    }

    fun notify(context: Context, snapshot: TransferSnapshot) {
        val manager = context.getSystemService(NotificationManager::class.java) ?: return
        runCatching { manager.notify(NOTIFICATION_ID, build(context, snapshot)) }
    }

    fun cancel(context: Context) {
        val manager = context.getSystemService(NotificationManager::class.java) ?: return
        manager.cancel(NOTIFICATION_ID)
    }

    fun foregroundInfo(context: Context, snapshot: TransferSnapshot): ForegroundInfo {
        val notification = build(context, snapshot)
        return if (Build.VERSION.SDK_INT >= 29) {
            ForegroundInfo(NOTIFICATION_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC)
        } else {
            ForegroundInfo(NOTIFICATION_ID, notification)
        }
    }

    private fun action(context: Context, requestCode: Int, title: String, actionName: String): Notification.Action {
        val intent = Intent(context, TransferActionReceiver::class.java).apply {
            action = actionName
            setPackage(context.packageName)
        }
        val pending = PendingIntent.getBroadcast(
            context,
            requestCode,
            intent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE,
        )
        return Notification.Action.Builder(null, title, pending).build()
    }
}
