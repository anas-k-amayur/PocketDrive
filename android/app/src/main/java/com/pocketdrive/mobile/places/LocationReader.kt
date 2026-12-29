package com.pocketdrive.mobile.places

import android.content.Context
import android.media.MediaMetadataRetriever
import android.net.Uri
import android.provider.MediaStore
import androidx.exifinterface.media.ExifInterface
import androidx.exifinterface.media.ExifInterface.*
import java.io.FileNotFoundException
import java.io.IOException
import java.time.LocalDateTime
import java.time.ZoneId
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter
import java.util.Locale

internal data class Observation(
    val status: String, val point: Point? = null, val source: String? = null,
    val altitude: Double? = null, val accuracy: Double? = null,
    val captured: Long? = null, val offset: String? = null, val gps: Long? = null,
)

internal object Coordinates {
    private val position = Regex("""([+-]\d{2}(?:\.\d+)?)([+-]\d{3}(?:\.\d+)?)([+-]\d+(?:\.\d+)?)?/?""")
    private val dateFormat = DateTimeFormatter.ofPattern("uuuu:MM:dd HH:mm:ss", Locale.ROOT)
        .withResolverStyle(java.time.format.ResolverStyle.STRICT)

    fun date(value: String?, offset: String?): Long? = runCatching {
        val local = LocalDateTime.parse(value ?: return null, dateFormat)
        local.atZone(if (offset == null) ZoneId.systemDefault() else ZoneOffset.of(offset)).toInstant().toEpochMilli()
    }.getOrNull()

    fun dms(value: String?, ref: String?, latitude: Boolean): Double {
        val positive = if (latitude) "N" else "E"
        val negative = if (latitude) "S" else "W"
        require(ref == positive || ref == negative)
        val parts = requireNotNull(value).split(',').map { rational ->
            val fields = rational.trim().split('/')
            require(fields.size == 2)
            val numerator = fields[0].toLong()
            val denominator = fields[1].toLong()
            require(numerator >= 0 && denominator > 0)
            numerator.toDouble() / denominator
        }
        require(parts.size == 3 && parts[1] < 60 && parts[2] < 60)
        val degrees = parts[0] + parts[1] / 60 + parts[2] / 3600
        require(degrees <= if (latitude) 90.0 else 180.0)
        return if (ref == negative) -degrees else degrees
    }

    fun video(value: String?): Observation {
        if (value == null) return Observation("none")
        val fields = position.matchEntire(value)?.groupValues ?: return Observation("corrupt")
        return try {
            Observation("indexed", Point(fields[1].toDouble(), fields[2].toDouble()), "video",
                fields[3].toDoubleOrNull()?.takeIf { it.isFinite() })
        } catch (_: IllegalArgumentException) { Observation("corrupt") }
    }

    fun exif(read: (String) -> String?): Observation {
        val offset = read(TAG_OFFSET_TIME_ORIGINAL)?.takeIf { runCatching { ZoneOffset.of(it) }.isSuccess }
        val captured = date(read(TAG_DATETIME_ORIGINAL), offset)
        val gps = date(listOfNotNull(read(TAG_GPS_DATESTAMP), read(TAG_GPS_TIMESTAMP)).joinToString(" "), "Z")
        val lat = read(TAG_GPS_LATITUDE)
        val lon = read(TAG_GPS_LONGITUDE)
        val ns = read(TAG_GPS_LATITUDE_REF)
        val ew = read(TAG_GPS_LONGITUDE_REF)
        if (lat == null && lon == null && ns == null && ew == null) {
            return Observation("none", captured = captured, offset = offset, gps = gps)
        }
        return try {
            Observation("indexed", Point(dms(lat, ns, true), dms(lon, ew, false)), "exif",
                captured = captured, offset = offset, gps = gps)
        } catch (_: IllegalArgumentException) { Observation("corrupt") }
    }
}

internal class LocationReader(private val context: Context) {
    fun read(uri: String, mime: String): Observation {
        if (!Places.permitted(context)) return Observation("denied")
        return try {
            val original = MediaStore.setRequireOriginal(Uri.parse(uri))
            context.contentResolver.openFileDescriptor(original, "r")?.use { fd ->
                if (mime.startsWith("video/")) {
                    val video = MediaMetadataRetriever()
                    try {
                        video.setDataSource(fd.fileDescriptor)
                        Coordinates.video(video.extractMetadata(MediaMetadataRetriever.METADATA_KEY_LOCATION))
                    } finally { video.release() }
                } else if (ExifInterface.isSupportedMimeType(mime) || mime in setOf("image/tiff","image/jpg")) {
                    val exif = ExifInterface(fd.fileDescriptor)
                    val data = Coordinates.exif(exif::getAttribute)
                    if (data.status == "none" && exif.getAttributeInt(TAG_IMAGE_WIDTH, 0) == 0 &&
                        mime in setOf("image/jpeg","image/png","image/tiff")) return Observation("corrupt")
                    data.copy(altitude = exif.getAltitude(Double.NaN).takeIf { it.isFinite() },
                        accuracy = exif.getAttributeDouble(TAG_GPS_H_POSITIONING_ERROR, Double.NaN)
                            .takeIf { it.isFinite() && it >= 0 })
                } else Observation("unsupported")
            } ?: Observation("unavailable")
        } catch (_: SecurityException) { Observation("denied") }
        catch (_: FileNotFoundException) { Observation("unavailable") }
        catch (_: UnsupportedOperationException) { Observation("unsupported") }
        catch (_: IOException) { Observation("failed") }
        catch (_: IllegalArgumentException) { Observation("corrupt") }
        catch (_: RuntimeException) { Observation("failed") }
    }
}
