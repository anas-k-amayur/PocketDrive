package com.pocketdrive.mobile.places

import android.content.Context
import kotlin.math.*

object World {
    data class Town(val point: Point, val name: String, val country: String)
    @Volatile private var bands: Map<Int, List<Town>>? = null
    fun towns(context: Context) = bands ?: synchronized(this) {
        bands ?: context.assets.open("towns.tsv").bufferedReader().useLines { lines ->
            lines.map { line ->
                val f = line.split('\t')
                Town(Point(f[0].toInt() / 10000.0, f[1].toInt() / 10000.0),
                    listOf(f[2], f[3]).filter(String::isNotBlank).joinToString(), f[4])
            }.groupBy { floor(it.point.lat).toInt() }
        }.also { bands = it }
    }
    fun cityAt(context: Context, latitude: Double, longitude: Double): String? {
        var best = sin(15 / 12742.0).pow(2)
        var name: String? = null
        for (i in floor(latitude - .14).toInt()..floor(latitude + .14).toInt()) {
            for ((p, label) in towns(context)[i].orEmpty()) {
                val h = sin(Math.toRadians(p.lat - latitude) / 2).pow(2) +
                    cos(Math.toRadians(latitude)) * cos(Math.toRadians(p.lat)) *
                    sin(Math.toRadians(p.lon - longitude) / 2).pow(2)
                if (h < best) { name = "≈ $label"; best = h }
            }
        }
        return name
    }
    data class Country(val name: String, val rings: List<List<Point>>) {
        val bounds = rings.flatten().let { p ->
            Bounds(p.minOf { it.lat }, p.minOf { it.lon }, p.maxOf { it.lat }, p.maxOf { it.lon })
        }
        fun contains(lat: Double, lon: Double): Boolean {
            if (lat !in bounds.south..bounds.north || lon !in bounds.west..bounds.east) return false
            var inside = false
            for (ring in rings) {
                var a = ring.last()
                for (b in ring) {
                    if ((a.lat > lat) != (b.lat > lat) &&
                        lon < (b.lon - a.lon) * (lat - a.lat) / (b.lat - a.lat) + a.lon) inside = !inside
                    a = b
                }
            }
            return inside
        }
    }
    @Volatile private var cached: List<Country>? = null
    fun countries(context: Context): List<Country> = cached ?: synchronized(this) {
        cached ?: context.assets.open("world.tsv").bufferedReader().useLines { lines ->
            lines.map { line ->
                val fields = line.split('\t')
                Country(fields.first(), fields.drop(1).map { ring ->
                    ring.split(' ').map {
                        Point(it.substringAfter(',').toInt() / 10000.0, it.substringBefore(',').toInt() / 10000.0)
                    }
                })
            }.toList()
        }.also { cached = it }
    }
    fun countryAt(context: Context, latitude: Double, longitude: Double) =
        countries(context).firstOrNull { it.contains(latitude, longitude) }?.name
}

internal object Mercator {
    fun x(lon: Double) = (lon + 180) / 360
    fun y(lat: Double) = (1 - asinh(tan(Math.toRadians(lat.coerceIn(-85.05112878, 85.05112878)))) / PI)
        .div(2).coerceIn(0.0, 1.0)
    fun lat(y: Double) = Math.toDegrees(atan(sinh(PI * (1 - 2 * y.coerceIn(0.0, 1.0)))))
    fun lon(x: Double) = (x - floor(x)) * 360 - 180
    fun tms(z: Int, row: Int) = (1 shl z) - 1 - row
}
