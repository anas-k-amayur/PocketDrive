package com.pocketdrive.mobile.places

import android.content.Context
import java.io.File
import java.io.InputStream
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.security.MessageDigest

/** Bounded UTF-8 polygons. Built-in country rings and imported administrative rings
 * use the same even/odd rule. No client paths are derived from names in the data. */
internal class Boundaries private constructor(
    val version: Int, val credit: String, areas: List<Pair<Int, World.Country>>
) {
    private val bands = buildMap<Int, MutableList<Pair<Int,World.Country>>> {
        for (area in areas.sortedWith(compareByDescending<Pair<Int,World.Country>> { it.first }
            .thenBy { with(it.second.bounds) { (north-south)*(east-west) } })) {
            val b = area.second.bounds
            for (band in kotlin.math.floor(b.south).toInt()..kotlin.math.floor(b.north).toInt())
                getOrPut(band) { mutableListOf() }.add(area)
        }
    }
    val names = areas.map { it.second.name }.distinct()
    data class Match(val label: String,val state: String?,val district: String?,val city: String?)
    fun at(lat: Double,lon: Double) = lookup(lat,lon)?.label
    fun lookup(lat: Double,lon: Double): Match? {
        val band = bands[kotlin.math.floor(lat).toInt()] ?: return null
        val hits = band.asSequence().filter { it.second.contains(lat,lon) }.distinctBy { it.first }
            .associate { it.first to it.second.name }
        if (hits.isEmpty()) return null
        return Match(hits.values.distinct().joinToString(),hits[0],hits[1],hits[2])
    }

    companion object {
        private val levels = listOf("state","district","city","town","village","locality")
        private val empty = Boundaries(1,"", emptyList())
        private const val LIMIT = 4194304
        @Volatile private var loaded: Boundaries? = null
        private fun file(c: Context) = File(c.filesDir,"boundaries.tsv")
        fun current(c: Context) = loaded ?: synchronized(this) {
            loaded ?: runCatching { file(c).inputStream().use { parse(read(it)) } }
                .getOrDefault(empty).also { loaded=it }
        }
        private fun read(input: InputStream): ByteArray {
            val output = ByteArrayOutputStream()
            val bytes = ByteArray(32768)
            while (true) {
                val n=input.read(bytes)
                if (n<0) break
                require(output.size()+n<=LIMIT)
                output.write(bytes,0,n)
            }
            return output.toByteArray()
        }
        @Synchronized fun replace(c: Context,input: InputStream?) {
            val target = file(c)
            if (input==null) {
                check(!target.exists() || target.delete())
                loaded=empty
            } else {
                val bytes=read(input)
                val dataset=parse(bytes)
                val tmp=File(c.filesDir,"boundaries.tmp")
                try {
                    tmp.outputStream().use { it.write(bytes); it.fd.sync() }
                    check(tmp.renameTo(target))
                    loaded=dataset
                } finally { tmp.delete() }
            }
        }
        fun parse(bytes: ByteArray): Boundaries {
            require(bytes.size in 1..LIMIT)
            val rows = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString()
                .removePrefix("\uFEFF").lineSequence().iterator()
            val credit = rows.next()
            require(credit.isNotBlank() && credit.length<=240 && credit.none(Char::isISOControl))
            val areas=mutableListOf<Pair<Int,World.Country>>()
            var points=0
            for (row in rows) {
                if (row.isEmpty()) continue
                require(row.length<=262144 && areas.size<4096)
                val fields=row.split('\t')
                val level=levels.indexOf(fields[0])
                require(level>=0 && fields.size>=3 && fields[1].isNotBlank() && fields[1].length<=120 &&
                    fields[1].none(Char::isISOControl))
                val area=World.Country(fields[1],fields.drop(2).map { ring ->
                    ring.split(' ').map { pair ->
                        val xy=pair.split(',')
                        require(xy.size==2 && ++points<=120000)
                        Point(xy[1].toDouble(),xy[0].toDouble())
                    }.also { require(it.size>=4 && it.first()==it.last()) }
                })
                with(area.bounds) { require(north>south && east>west && east-west<=180) }
                areas.add(level to area)
            }
            require(areas.isNotEmpty())
            val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
            return Boundaries(2+(ByteBuffer.wrap(digest).order(java.nio.ByteOrder.LITTLE_ENDIAN).int and 0x3fffffff),
                credit,areas)
        }
    }
}
