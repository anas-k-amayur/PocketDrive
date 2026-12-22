package com.pocketdrive.mobile.transfer

import android.content.Context
import android.net.Uri
import com.pocketdrive.mobile.transport.ApiFailure
import com.pocketdrive.mobile.transport.MAX_TEST_SIZE
import com.pocketdrive.mobile.transport.PocketDriveApi
import com.pocketdrive.mobile.transport.TransferStatus
import com.pocketdrive.mobile.transport.hexDigest
import org.json.JSONObject
import java.io.EOFException
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.security.MessageDigest

class TestTransfers(private val context: Context) {
    private val resolver = context.contentResolver
    private val preferences = context.getSharedPreferences("phase0_transfers", Context.MODE_PRIVATE)
    private val workDirectory = File(context.filesDir, "test-downloads")

    fun selected(fingerprint: String): Uri? =
        preferences.getString("source.$fingerprint", null)?.let(Uri::parse)

    fun isSelected(uri: Uri): Boolean = preferences.all.any { (key, value) ->
        key.startsWith("source.") && value == uri.toString()
    }

    fun select(fingerprint: String, uri: Uri) {
        if (!preferences.edit().putString("source.$fingerprint", uri.toString()).commit()) {
            throw IOException("Android could not save the selected file.")
        }
    }

    fun lastTransferId(fingerprint: String): String? = job(fingerprint)?.optString("id")

    fun upload(
        api: PocketDriveApi,
        fingerprint: String,
        source: Uri,
        progress: (String) -> Unit,
    ): TransferStatus {
        progress("Reading the source and calculating SHA-256…")
        val file = open(source).use { digest(it, MAX_TEST_SIZE) }
        val saved = job(fingerprint)
        val previousId = saved?.optString("id")?.takeIf {
            saved.optString("uri") == source.toString() && saved.optString("sha256") == file.sha256 &&
                saved.optLong("size") == file.size
        }
        val previous = previousId?.let {
            try {
                api.inspect(it)
            } catch (error: ApiFailure) {
                if (error.status != 404) throw error
                null
            }
        }
        val status = previous?.takeIf { it.state != "canceled" } ?: api.create(file.size, file.sha256)
        checkEquivalent(status, file)
        val record = JSONObject().put("id", status.id).put("uri", source.toString())
            .put("sha256", file.sha256).put("size", file.size)
        if (!preferences.edit().putString("upload.$fingerprint", record.toString()).commit()) {
            throw IOException("Android could not save the transfer ID.")
        }
        if (status.state == "complete") return status

        progress("Transfer ${status.id}\nResuming at ${status.receivedBytes} of ${file.size} bytes.")
        try {
            uploadRemaining(api, status, source, file, progress)
        } catch (error: ApiFailure) {
            if (error.status != 409) throw error
            val current = api.inspect(status.id)
            checkEquivalent(current, file)
            if (current.state == "complete") return current
            if (current.state != "uploading") throw error
            uploadRemaining(api, current, source, file, progress)
        }
        return api.complete(status.id).also {
            checkEquivalent(it, file)
            if (it.id != status.id || it.state != "complete") throw IOException("Windows did not finalize the upload.")
        }
    }

    private fun uploadRemaining(
        api: PocketDriveApi,
        status: TransferStatus,
        source: Uri,
        file: Digest,
        progress: (String) -> Unit,
    ) {
        if (status.receivedBytes == file.size) return
        val buffer = ByteArray(status.chunkSize)
        open(source).use { input ->
            input.skipExactly(status.receivedBytes, buffer)
            var offset = status.receivedBytes
            while (offset < file.size) {
                interrupted()
                val count = minOf(buffer.size.toLong(), file.size - offset).toInt()
                input.readExactly(buffer, count)
                val response = api.upload(status.id, offset / status.chunkSize, buffer, count)
                val nextOffset = offset + count
                checkEquivalent(response, file)
                if (response.id != status.id || response.chunkSize != status.chunkSize ||
                    response.state != "uploading" || response.receivedBytes != nextOffset) {
                    throw IOException("Windows returned an unexpected upload offset.")
                }
                offset = nextOffset
                progress("Transfer ${status.id}\nUploaded $offset of ${file.size} bytes.")
            }
            if (input.read() != -1) throw IOException("The selected file grew while it was being uploaded.")
        }
    }

    fun download(
        api: PocketDriveApi,
        id: String,
        fingerprint: String,
        progress: (String) -> Unit,
    ): File {
        val status = api.inspect(id)
        check(status.state == "complete") { "Windows must finish and verify this transfer before download." }
        val directory = File(workDirectory, fingerprint)
        if (!directory.isDirectory && !directory.mkdirs()) throw IOException("Android could not create the test folder.")
        val staging = File(directory, "${status.id}-${status.sha256}.partial")
        val verified = File(directory, "${status.id}-${status.sha256}.verified")
        if (verified.isFile && isVerified(verified, status)) return verified
        if (verified.isFile && !verified.delete()) throw IOException("Could not remove the damaged test download.")
        if (staging.length() > status.size && !staging.delete()) throw IOException("Could not reset the partial download.")
        val offset = staging.length()
        if (offset < status.size || !staging.exists()) {
            api.download(id, offset).use { response ->
                val expected = status.size - offset
                val expectedRange = "bytes $offset-${status.size - 1}/${status.size}"
                if ((offset == 0L && response.code != 200) ||
                    (offset > 0L && (response.code != 206 || response.header("Content-Range") != expectedRange))) {
                    throw IOException("Windows returned an unexpected download range.")
                }
                val body = response.body ?: throw IOException("Windows returned no download data.")
                if (body.contentLength() != expected) throw IOException("Windows returned an unexpected download size.")
                val input = body.byteStream()
                val buffer = ByteArray(128 * 1024)
                staging.outputStreamAt(offset).use { output ->
                    var bytes = offset
                    var reported = offset - (1024 * 1024)
                    while (bytes < status.size) {
                        interrupted()
                        val count = input.read(buffer, 0, minOf(buffer.size.toLong(), status.size - bytes).toInt())
                        if (count < 0) throw EOFException("The download stopped. Use Download transfer to resume.")
                        output.write(buffer, 0, count)
                        bytes += count
                        if (bytes - reported >= 1024 * 1024 || bytes == status.size) {
                            reported = bytes
                            progress("Downloaded $bytes of ${status.size} bytes.")
                        }
                    }
                    output.fd.sync()
                }
            }
        }
        progress("Verifying the downloaded SHA-256…")
        if (!isVerified(staging, status)) {
            staging.delete()
            throw IOException("Downloaded SHA-256 did not match. Download the transfer again.")
        }
        if (!staging.renameTo(verified)) throw IOException("Android could not finalize the verified test download.")
        return verified
    }

    fun export(source: File, destination: Uri) {
        source.inputStream().use { input ->
            val output = resolver.openOutputStream(destination, "w")
                ?: throw IOException("Android could not open the selected download destination.")
            output.use { input.copyTo(it, 128 * 1024) }
        }
    }

    private fun isVerified(file: File, status: TransferStatus): Boolean =
        file.length() == status.size && file.inputStream().use { digest(it, status.size).sha256 == status.sha256 }

    private fun File.outputStreamAt(offset: Long) = java.io.FileOutputStream(this, offset > 0)

    private fun open(source: Uri): InputStream = resolver.openInputStream(source)
        ?: throw IOException("Android could not open the selected file. Choose it again.")

    private fun job(fingerprint: String): JSONObject? =
        preferences.getString("upload.$fingerprint", null)?.let(::JSONObject)

    private fun checkEquivalent(status: TransferStatus, file: Digest) {
        if (status.size != file.size || status.sha256 != file.sha256) {
            throw IOException("The Windows transfer does not match the selected test file.")
        }
    }

    private fun digest(input: InputStream, limit: Long): Digest {
        val hash = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(128 * 1024)
        var bytes = 0L
        while (true) {
            interrupted()
            val count = input.read(buffer)
            if (count < 0) return Digest(bytes, hash.digest().hexDigest())
            bytes += count
            if (bytes > limit) throw IOException("The file exceeds the size allowed for this test.")
            hash.update(buffer, 0, count)
        }
    }

    private fun InputStream.readExactly(buffer: ByteArray, count: Int) {
        var received = 0
        while (received < count) {
            val bytes = read(buffer, received, count - received)
            if (bytes < 0) throw EOFException("The selected file changed while it was being uploaded.")
            received += bytes
        }
    }

    private fun InputStream.skipExactly(count: Long, buffer: ByteArray) {
        var remaining = count
        while (remaining > 0) {
            interrupted()
            val skipped = skip(remaining)
            if (skipped > 0) {
                remaining -= skipped
                continue
            }
            val bytes = read(buffer, 0, minOf(remaining, buffer.size.toLong()).toInt())
            if (bytes < 0) throw EOFException("The selected file no longer contains the saved upload offset.")
            remaining -= bytes
        }
    }

    private fun interrupted() {
        if (Thread.currentThread().isInterrupted) throw IOException("The transfer was interrupted.")
    }

    private data class Digest(val size: Long, val sha256: String)
}
