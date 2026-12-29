package com.pocketdrive.mobile.places

import com.pocketdrive.mobile.backup.RemoteMedia

data class Point(val lat: Double, val lon: Double) {
    init { require(lat in -90.0..90.0 && lon in -180.0..180.0) }
}

data class Bounds(
    val south: Double = -90.0, val west: Double = -180.0,
    val north: Double = 90.0, val east: Double = 180.0,
)

enum class MediaSource { ALL, DEVICE, BACKED_UP, BACKUP_ONLY, LOCAL_ONLY, UNAVAILABLE }
enum class Section { MAP, WITHOUT_LOCATION, PENDING, DENIED, FAILED, HIDDEN, CONFLICTS, ALL }
enum class GroupBy { COUNTRY, CITY, MANUAL, RECENT, FREQUENT, YEAR, MONTH, DAY, TRIP, ALBUM, DEVICE, STATE, DISTRICT, CITY_BOUNDARY }
enum class Badge { LOCAL, BOTH, REMOTE, OFFLINE, MISSING, MIXED }
enum class Edit { MANUAL, CLEAR, HIDDEN, REMOVED }

data class SavedPlace(val id: Long, val name: String, val point: Point, val radius: Double = 500.0, val icon: String = "")

data class PlaceFilter(
    val bounds: Bounds = Bounds(), val source: MediaSource = MediaSource.ALL,
    val section: Section = Section.MAP, val text: String = "", val album: String = "",
    val device: String = "", val country: String = "", val name: String = "",
    val gps: String = "", // manual, exif, video or sync
    val video: Boolean? = null, val start: Long? = null, val endExclusive: Long? = null,
    val trip: Long? = null, val near: SavedPlace? = null, val day: String = "",
    val ids: Set<Long> = emptySet(), val oldestFirst: Boolean = false,
    val state: String = "", val district: String = "", val city: String = "",
)

data class PlacePhoto(
    val id: Long, val name: String, val localKey: String?, val remote: RemoteMedia?,
    val point: Point?, val place: String, val country: String, val captured: Long,
    val album: String, val device: String, val gps: String, val status: String, val badge: Badge,
)

data class Marker(val point: Point, val bounds: Bounds, val count: Int, val badge: Badge, val photo: PlacePhoto)
data class PlaceGroup(val label: String, val count: Int, val bounds: Bounds, val first: Long, val last: Long,
                      val photo: PlacePhoto, val trip: Long? = null)
data class IndexStats(val total: Int, val gps: Int, val without: Int, val pending: Int, val denied: Int, val failed: Int)
data class TripRules(val maxGapHours: Int = 36, val distanceKm: Double = 500.0,
                     val minDurationMinutes: Int = 60, val minPhotos: Int = 3)

