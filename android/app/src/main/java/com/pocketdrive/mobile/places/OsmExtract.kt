package com.pocketdrive.mobile.places

import android.util.Xml
import org.xmlpull.v1.XmlPullParser
import java.io.FilterInputStream
import java.io.IOException
import java.io.InputStream
import java.util.zip.GZIPInputStream

/** Bounded import of node-first OSM XML. No external references, relations or remote source. */
internal object OsmExtract {
    class TooLarge : IOException()
    class NoFeatures : IOException()
    private const val MAX_BYTES = 24 * 1024 * 1024
    private const val MAX_TILES = 384
    enum class Layer { PARK, WATER, STREAM, BUILDING, ROAD, MAIN, PLACE }
    data class XY(val x: Double, val y: Double)
    data class Feature(val layer: Layer, val points: List<XY>, val name: String?) {
        val left = points.minOf { it.x }
        val right = points.maxOf { it.x }
        val top = points.minOf { it.y }
        val bottom = points.maxOf { it.y }
    }

    class Plan(val tiles: Map<AtlasView.Key,List<Feature>>) {
        val minZoom = tiles.keys.minOf { it.z }
        val maxZoom = tiles.keys.maxOf { it.z }
        val spaceMiB = 32 + (tiles.size + 1) / 2
        // Fit the detailed area even if a single overview tile covers a whole town.
        val bounds: Bounds
        init {
            val keys = tiles.keys.filter { it.z == maxZoom }
            val n = (1 shl maxZoom).toDouble()
            bounds = Bounds(Mercator.lat((keys.maxOf { it.y } + 1) / n),
                keys.minOf { it.x } / n * 360 - 180, Mercator.lat(keys.minOf { it.y } / n),
                (keys.maxOf { it.x } + 1) / n * 360 - 180)
        }
    }

    // Enforce limits both before and after inflation, including documents with huge single tokens.
    private class Limited(input: InputStream, val check: () -> Unit, val xml: Boolean) : FilterInputStream(input) {
        private var total = 0L
        private var span = 0
        private fun count(byte: Int) {
            if (++total > MAX_BYTES) throw TooLarge()
            if (xml) {
                require(byte != 0)
                if (byte == '<'.code) span = 0
                if (++span > 65536) throw TooLarge()
            }
        }
        override fun read(): Int {
            check()
            return super.read().also { if (it >= 0) count(it) }
        }
        override fun read(b: ByteArray, off: Int, len: Int): Int {
            check()
            val read = super.read(b,off,len)
            for (i in off until off + read) count(b[i].toInt())
            return read
        }
    }

    fun prepare(input: InputStream, check: () -> Unit): Plan {
        val stream = Limited(input,check,false).buffered()
        stream.mark(2)
        val gzip = stream.read() == 0x1f && stream.read() == 0x8b
        stream.reset()
        val features = Limited(if (gzip) GZIPInputStream(stream) else stream,check,true).use {
            parse(it,check)
        }
        if (features.isEmpty()) throw NoFeatures()
        return plan(features.sortedBy { it.layer },check)
    }

    private fun parse(input: InputStream, check: () -> Unit): List<Feature> {
        val xml = Xml.newPullParser()
        xml.setFeature(XmlPullParser.FEATURE_PROCESS_DOCDECL,false)
        xml.setInput(input,"UTF-8")
        val nodes = HashMap<Long,XY>()
        val features = mutableListOf<Feature>()
        var references = 0
        var node: XY? = null
        var way: MutableList<XY>? = null
        var layer: Layer? = null
        var name: String? = null
        fun attr(key: String) = requireNotNull(xml.getAttributeValue(null,key))
        while (true) {
            check()
            val event = xml.nextToken()
            require(xml.depth <= 16)
            when (event) {
                XmlPullParser.END_DOCUMENT -> break
                XmlPullParser.DOCDECL, XmlPullParser.ENTITY_REF -> throw IOException()
                XmlPullParser.START_TAG -> when (xml.depth) {
                    1 -> require(xml.name == "osm")
                    2 -> {
                        name = null
                        layer = null
                        node = null
                        way = null
                        when (xml.name) {
                            "node" -> {
                                val lat = attr("lat").toDouble()
                                val lon = attr("lon").toDouble()
                                require(lat in -85.05112878..85.05112878 && lon in -180.0..180.0)
                                node = XY(Mercator.x(lon),Mercator.y(lat))
                                require(nodes.put(attr("id").toLong(),node) == null)
                                if (nodes.size > 60000) throw TooLarge()
                            }
                            "way" -> way = ArrayList()
                        }
                    }
                    3 -> {
                        if (node == null && way == null) continue
                        if (xml.name == "nd" && way != null) {
                            if (++references > 150000 || way.size >= 8000) throw TooLarge()
                            val point = nodes[attr("ref").toLong()]
                            // Never draw across a missing segment.
                            if (point == null) way = null else way.add(point)
                        }
                        if (xml.name != "tag") continue
                        val key = attr("k")
                        val value = attr("v")
                        if (value.isBlank()) continue
                        if (key == "name" && value.length <= 96 && value.none { it.isISOControl() }) name = value
                        if (node != null) {
                            if (key == "place") layer = Layer.PLACE
                        } else when (key) {
                            "highway" -> when (value) {
                                "motorway","trunk","primary","secondary" -> layer = Layer.MAIN
                                "construction","proposed" -> Unit
                                else -> layer = Layer.ROAD
                            }
                            "building" -> if (value != "no") layer = Layer.BUILDING
                            "natural" -> if (value == "water") layer = Layer.WATER
                            "waterway" -> if (layer != Layer.WATER) layer = Layer.STREAM
                            "leisure" -> if (value == "park") layer = Layer.PARK
                            "landuse" -> if (value in listOf("forest","grass","recreation_ground")) layer = Layer.PARK
                        }
                    }
                }
                XmlPullParser.END_TAG -> if (xml.depth == 2 && layer != null) {
                    if (node != null && name != null) features.add(Feature(Layer.PLACE,listOf(node),name))
                    if (way != null && way.size >= 2) {
                        if ((layer == Layer.BUILDING || layer == Layer.PARK || layer == Layer.WATER) &&
                            (way.size < 4 || way.first() != way.last())) continue
                        features.add(Feature(layer,way,name))
                    }
                    if (features.size > 20000) throw TooLarge()
                }
            }
        }
        return features
    }

    private fun plan(features: List<Feature>, check: () -> Unit): Plan {
        val tiles = linkedMapOf<AtlasView.Key,List<Feature>>()
        var cost = 0
        for (zoom in 11..17) {
            val n = 1 shl zoom
            fun index(v: Double) = (v * n).toInt().coerceIn(0,n-1)
            val level = linkedMapOf<AtlasView.Key,MutableList<Feature>>()
            for (feature in features) {
                check()
                if (feature.layer == Layer.BUILDING && zoom < 15) continue
                for (x in index(feature.left)..index(feature.right)) {
                    for (y in index(feature.top)..index(feature.bottom)) {
                        val list = level.getOrPut(AtlasView.Key(zoom,x,y)) { ArrayList() }
                        cost += feature.points.size
                        if (tiles.size + level.size > MAX_TILES || cost > 2000000 || list.size >= 10000) {
                            // Drop an incomplete zoom as a unit. Require at least street level detail.
                            if (zoom <= 14 || tiles.isEmpty()) throw TooLarge()
                            return Plan(tiles)
                        }
                        list.add(feature)
                    }
                }
            }
            tiles.putAll(level)
        }
        return Plan(tiles)
    }
}
