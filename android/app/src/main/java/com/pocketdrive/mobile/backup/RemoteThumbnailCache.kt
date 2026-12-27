package com.pocketdrive.mobile.backup

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import java.io.File

class RemoteThumbnailCache(context: Context, private val budgetBytes: Long = 100L * 1024 * 1024) {
    private val directory = File(context.applicationContext.filesDir, "thumbnails")
    private val lock = Any()

    fun get(sha256: String): Bitmap? {
        if (!isValidHash(sha256)) return null
        val file = fileFor(sha256)
        if (!file.exists()) return null
        return runCatching {
            file.setLastModified(System.currentTimeMillis())
            BitmapFactory.decodeFile(file.absolutePath)
        }.getOrNull()
    }

    fun save(sha256: String, bytes: ByteArray) {
        if (!isValidHash(sha256) || bytes.isEmpty() || bytes.size > 2 * 1024 * 1024) return
        synchronized(lock) {
            if (!directory.exists()) directory.mkdirs()
            val target = fileFor(sha256)
            val temp = File(directory, "$sha256.tmp")
            runCatching {
                temp.outputStream().use {
                    it.write(bytes)
                    it.fd.sync()
                }
                if (target.exists()) target.delete()
                temp.renameTo(target)
                pruneIfNeeded()
            }.onFailure { temp.delete() }
        }
    }

    fun exists(sha256: String): Boolean = isValidHash(sha256) && fileFor(sha256).exists()

    fun delete(sha256: String) {
        if (!isValidHash(sha256)) return
        synchronized(lock) {
            runCatching {
                val file = fileFor(sha256)
                if (file.exists()) file.delete()
            }
        }
    }

    private fun pruneIfNeeded() {
        val files = directory.listFiles()?.filter { it.isFile && !it.name.endsWith(".tmp") } ?: return
        var total = files.sumOf { it.length() }
        if (total <= budgetBytes) return
        val goal = budgetBytes * 85 / 100
        for (file in files.sortedBy { it.lastModified() }) {
            if (total <= goal) break
            val size = file.length()
            if (file.delete()) total -= size
        }
    }

    private fun fileFor(sha256: String) = File(directory, "$sha256.jpg")

    private fun isValidHash(value: String): Boolean =
        value.length == 64 && value.all { it in '0'..'9' || it in 'a'..'f' }
}
