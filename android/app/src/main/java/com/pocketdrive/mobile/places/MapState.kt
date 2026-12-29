package com.pocketdrive.mobile.places

import android.os.Bundle

/** Activity state contains search criteria only. Never persist query results,
 * checked IDs, pending bulk edits, permissions or server credentials here. */
internal object MapState {
    fun save(filter: PlaceFilter, scope: Long): Bundle? = with(filter) {
        if (ids.isNotEmpty() || section != Section.MAP ||
            listOf(text,album,device,country,name,state,district,city,near?.name.orEmpty()).any { it.length > 1024 })
            return null
        Bundle().apply {
            putLong("scope",scope)
            putString("source",source.name)
            putString("text",text)
            putString("album",album)
            putString("device",device)
            putString("country",country)
            putString("state",state)
            putString("district",district)
            putString("city",city)
            putString("name",name)
            putString("gps",gps)
            putString("day",day)
            video?.let { putBoolean("video",it) }
            start?.let { putLong("start",it) }
            endExclusive?.let { putLong("end",it) }
            trip?.let { putLong("trip",it) }
            putBoolean("ascending",oldestFirst)
            putDoubleArray("bounds",doubleArrayOf(bounds.south,bounds.west,bounds.north,bounds.east))
            near?.let {
                putLong("place",it.id)
                putString("placeName",it.name)
                putString("icon",it.icon)
                putDoubleArray("near",doubleArrayOf(it.point.lat,it.point.lon,it.radius))
            }
        }
    }

    fun load(state: Bundle?, scope: Long): PlaceFilter {
        if (state == null || state.getLong("scope") != scope) return PlaceFilter()
        return runCatching {
            with(state) {
                val b = requireNotNull(getDoubleArray("bounds"))
                val region = Bounds(b[0],b[1],b[2],b[3])
                val saved = getDoubleArray("near")?.let {
                    SavedPlace(getLong("place"),getString("placeName").orEmpty(),
                        Point(it[0],it[1]),it[2],getString("icon").orEmpty())
                }
                PlaceFilter(bounds=region, source=MediaSource.valueOf(requireNotNull(getString("source"))),
                    text=getString("text").orEmpty(),album=getString("album").orEmpty(),
                    device=getString("device").orEmpty(),country=getString("country").orEmpty(),
                    state=getString("state").orEmpty(),district=getString("district").orEmpty(),
                    city=getString("city").orEmpty(),name=getString("name").orEmpty(),gps=getString("gps").orEmpty(),day=getString("day").orEmpty(),
                    video=if (containsKey("video")) getBoolean("video") else null,
                    start=if (containsKey("start")) getLong("start") else null,
                    endExclusive=if (containsKey("end")) getLong("end") else null,
                    trip=if (containsKey("trip")) getLong("trip") else null,near=saved,
                    oldestFirst=getBoolean("ascending"))
            }
        }.getOrDefault(PlaceFilter())
    }
}

