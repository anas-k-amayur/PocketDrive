package com.pocketdrive.mobile.places

import kotlin.math.*

internal object TripDetection {
    fun distanceKm(a: Point, b: Point): Double {
        val dLat = Math.toRadians(b.lat-a.lat)
        val dLon = Math.toRadians(b.lon-a.lon)
        val h = sin(dLat/2).pow(2) + cos(Math.toRadians(a.lat)) * cos(Math.toRadians(b.lat)) * sin(dLon/2).pow(2)
        return 2 * PhotoQuery.EARTH_RADIUS / 1000 * asin(sqrt(h.coerceIn(0.0,1.0)))
    }

    fun split(rules: TripRules, previous: Point, current: Point, gapMillis: Long) =
        gapMillis<0 || gapMillis > rules.maxGapHours*3_600_000L || distanceKm(previous,current)>rules.distanceKm

    fun keep(rules: TripRules, count: Int, elapsed: Long) =
        count>=rules.minPhotos && elapsed>=rules.minDurationMinutes*60_000L
}

internal class Trips(private val places: Places) {
    private val db get() = places.db
    fun create(name: String, filter: PlaceFilter): Long = db.write {
        require(name.isNotBlank())
        val id = insert(name,false)
        modify(id,filter,true)
        id
    }
    private fun insert(name: String, automatic: Boolean): Long {
        db.execSQL("INSERT INTO place_trip(name,automatic) VALUES(?,?)", arrayOf<Any>(name.take(160), if (automatic) 1 else 0))
        return db.rawQuery("SELECT last_insert_rowid()",null).use { it.moveToFirst();it.getLong(0) }
    }
    fun modify(id: Long, filter: PlaceFilter, add: Boolean) = db.write {
        require(id>0)
        places.affected(filter) { selected ->
            if (add) db.execSQL("INSERT OR IGNORE INTO place_member SELECT ?,id FROM ($selected)",arrayOf(id))
            else db.execSQL("DELETE FROM place_member WHERE trip=? AND id IN ($selected)",arrayOf(id))
            db.execSQL("UPDATE place_trip SET automatic=0 WHERE id=?",arrayOf(id))
        }
    }
    fun rename(id: Long, name: String) {
        require(name.isNotBlank())
        db.execSQL("UPDATE place_trip SET name=?,automatic=0 WHERE id=?",arrayOf<Any>(name.take(160),id))
    }
    fun delete(id: Long) = db.write {
        db.execSQL("DELETE FROM place_member WHERE trip=?",arrayOf(id))
        db.execSQL("DELETE FROM place_trip WHERE id=?",arrayOf(id))
    }
    fun clear() = db.write {
        db.execSQL("DELETE FROM place_member")
        db.execSQL("DELETE FROM place_trip")
    }

    /** Walk ordered, scoped evidence once. Even a single trip spanning the whole library uses
     * constant JVM memory. Edits pin the affected group before suggestions are regenerated. */
    fun generate(rules: TripRules) {
        require(rules.maxGapHours>0 && rules.distanceKm.isFinite() && rules.distanceKm>0 &&
            rules.minDurationMinutes>=0 && rules.minPhotos>0)
        if (!places.settings.getBoolean("timeline",true) || !places.settings.getBoolean("trips",true)) return
        db.write {
            db.execSQL("DELETE FROM place_member WHERE trip IN (SELECT id FROM place_trip WHERE automatic=1)")
            db.execSQL("DELETE FROM place_trip WHERE automatic=1")
            var first = 0L
            var last = 0L
            var previous: Point? = null
            var count = 0
            var trip = 0L
            fun finish() {
                if (trip>0 && !TripDetection.keep(rules,count,last-first)) delete(trip)
                trip = 0
                count = 0
            }
            places.select(PlaceFilter(),"""SELECT id,lat,lon,captured,day,coalesce(nullif(label,''),country)
                FROM hits WHERE captured>0 AND day IS NOT NULL
                AND id NOT IN (SELECT pm.id FROM place_member pm JOIN place_trip t ON t.id=pm.trip AND t.automatic=0)
                ORDER BY captured,id""").use { c ->
                db.compileStatement("INSERT INTO place_member VALUES(?,?)").use { member ->
                    while (c.moveToNext()) {
                        places.signal?.throwIfCanceled()
                        val point = Point(c.getDouble(1),c.getDouble(2))
                        val time = c.getLong(3)
                        previous?.let { if (TripDetection.split(rules,it,point,time-last)) finish() }
                        if (trip==0L) {
                            first = time
                            trip = insert(listOf(c.getString(5), c.getString(4)).filter { it.isNotBlank() }
                                .joinToString(" · "),true)
                        }
                        member.bindLong(1,trip)
                        member.bindLong(2,c.getLong(0))
                        member.execute()
                        last = time
                        previous = point
                        count++
                    }
                }
            }
            finish()
        }
    }
}
