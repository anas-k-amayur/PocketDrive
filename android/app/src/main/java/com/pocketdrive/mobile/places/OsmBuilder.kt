package com.pocketdrive.mobile.places

import android.database.sqlite.SQLiteDatabase
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import com.pocketdrive.mobile.places.OsmExtract.Feature
import com.pocketdrive.mobile.places.OsmExtract.Layer
import java.io.ByteArrayOutputStream
import java.io.File

/** Build plain TMS MBTiles in private scratch space. Only rendered pixels and map metadata leave the builder. */
internal object OsmBuilder {
    private const val CREDIT = "© OpenStreetMap contributors · ODbL · https://www.openstreetmap.org/copyright"

    fun install(directory: File, store: RasterStore, plan: OsmExtract.Plan, name: String, version: String,
                check: () -> Unit, progress: (Long) -> Unit): Region {
        require(valid(name,version))
        check()
        directory.requireMapSpace(plan.spaceMiB.toLong() shl 20)
        val temp = File.createTempFile("osm",".building",directory)
        try {
            // Avoid writing device locale metadata into an exportable region.
            SQLiteDatabase.openDatabase(temp.path,null,
                SQLiteDatabase.CREATE_IF_NECESSARY or SQLiteDatabase.NO_LOCALIZED_COLLATORS).use { db ->
                // Keep the file self-contained for export, including on devices defaulting to WAL.
                db.disableWriteAheadLogging()
                db.beginTransaction()
                try {
                    db.execSQL("CREATE TABLE metadata(name TEXT PRIMARY KEY,value TEXT)")
                    db.execSQL("""CREATE TABLE tiles(zoom_level INTEGER,tile_column INTEGER,tile_row INTEGER,
                        tile_data BLOB, PRIMARY KEY(zoom_level,tile_column,tile_row))""")
                    val b = plan.bounds
                    val metadata = mapOf("name" to name, "version" to version, "attribution" to CREDIT,
                        "format" to "png", "scheme" to "tms", "type" to "baselayer",
                        "minzoom" to plan.minZoom.toString(), "maxzoom" to plan.maxZoom.toString(),
                        "bounds" to listOf(b.west,b.south,b.east,b.north).joinToString(","))
                    for ((key,value) in metadata) db.execSQL("INSERT INTO metadata VALUES(?,?)",arrayOf(key,value))
                    val renderer = Renderer()
                    try {
                        db.compileStatement("INSERT INTO tiles VALUES(?,?,?,?)").use { insert ->
                            var done = 0L
                            for ((key,items) in plan.tiles) {
                                check()
                                insert.bindLong(1,key.z.toLong())
                                insert.bindLong(2,key.x.toLong())
                                insert.bindLong(3,Mercator.tms(key.z,key.y).toLong())
                                insert.bindBlob(4,renderer.draw(key,items,check))
                                insert.executeInsert()
                                progress(++done)
                            }
                        }
                    } finally { renderer.image.recycle() }
                    check()
                    db.setTransactionSuccessful()
                } finally { db.endTransaction() }
            }
            return temp.inputStream().use { store.install(it,null,false,null,check,{}) }
        } finally { SQLiteDatabase.deleteDatabase(temp) }
    }

    fun valid(name: String, version: String) = name.isNotBlank() && name.length <= 96 &&
        version.isNotBlank() && version.length <= 32 && name.none { it.isISOControl() } && version.none { it.isISOControl() }

    private class Renderer {
        val image = Bitmap.createBitmap(256,256,Bitmap.Config.ARGB_8888)
        private val canvas = Canvas(image)
        private val path = Path()
        private val pen = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            strokeJoin = Paint.Join.ROUND
            strokeCap = Paint.Cap.ROUND
            textAlign = Paint.Align.CENTER
        }
        private val png = ByteArrayOutputStream()
        private fun drawPath(color: Long, width: Float = 0f) {
            pen.color = color.toInt()
            pen.style = if (width == 0f) Paint.Style.FILL else Paint.Style.STROKE
            pen.strokeWidth = width
            canvas.drawPath(path,pen)
        }

        fun draw(key: AtlasView.Key, items: List<Feature>, check: () -> Unit): ByteArray {
            val n = 1 shl key.z
            fun x(p: OsmExtract.XY) = ((p.x * n - key.x) * 256).toFloat()
            fun y(p: OsmExtract.XY) = ((p.y * n - key.y) * 256).toFloat()
            image.eraseColor(0xfff5f3e9.toInt())
            for (item in items) {
                check()
                if (item.layer == Layer.PLACE) continue
                path.rewind()
                for ((i,p) in item.points.withIndex()) {
                    if (i == 0) path.moveTo(x(p),y(p)) else path.lineTo(x(p),y(p))
                }
                when (item.layer) {
                    Layer.PARK -> drawPath(0xffbddeae)
                    Layer.WATER -> drawPath(0xff9ccfea)
                    Layer.STREAM -> drawPath(0xff74bada,2f)
                    Layer.BUILDING -> { drawPath(0xffe6d5c7); drawPath(0xffb9a899,0.8f) }
                    Layer.ROAD -> { drawPath(0xffb2aeaa,3f); drawPath(0xffffffff,1.6f) }
                    Layer.MAIN -> { drawPath(0xffcf915e,5f); drawPath(0xffffd690,3.5f) }
                    Layer.PLACE -> Unit
                }
            }

            // Label places and main roads first. Keep labels inside this tile and avoid overlaps.
            val occupied = ArrayList<RectF>()
            pen.style = Paint.Style.FILL
            for (item in items.asReversed()) {
                check()
                if (occupied.size == 20) break
                val label = item.name ?: continue
                if (item.layer != Layer.PLACE && key.z < 14 || item.layer == Layer.BUILDING && key.z < 17) continue
                val points = item.points
                val mid = points[points.size / 2]
                val ax = if (points.size == 2) (x(points.first()) + x(mid)) * .5f else x(mid)
                val ay = if (points.size == 2) (y(points.first()) + y(mid)) * .5f else y(mid)
                if (ax !in 0f..256f || ay !in 0f..256f) continue
                pen.textSize = if (item.layer == Layer.PLACE) 13f else 11f
                val width = pen.measureText(label) + 6
                if (width > 252f) continue
                val left = (ax - width / 2).coerceIn(2f,254f - width)
                val top = (ay - 9).coerceIn(2f,236f)
                val box = RectF(left,top,left + width,top + 18f)
                if (occupied.any { RectF.intersects(it,box) }) continue
                occupied.add(box)
                pen.color = 0xefffffff.toInt()
                canvas.drawRoundRect(box,3f,3f,pen)
                pen.color = 0xff243d40.toInt()
                canvas.drawText(label,box.centerX(),box.centerY() - (pen.ascent() + pen.descent()) / 2,pen)
            }
            png.reset()
            check(image.compress(Bitmap.CompressFormat.PNG,100,png))
            return png.toByteArray()
        }
    }
}
