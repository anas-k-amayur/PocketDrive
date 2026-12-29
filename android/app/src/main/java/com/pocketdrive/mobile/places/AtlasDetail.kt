package com.pocketdrive.mobile.places

import android.content.Context
import android.graphics.Canvas
import android.graphics.Paint
import android.graphics.Path
import android.graphics.RectF
import android.os.CancellationSignal
import android.util.LruCache
import java.io.ByteArrayInputStream
import java.io.DataInputStream
import java.nio.ByteBuffer
import java.util.zip.GZIPInputStream
import kotlin.math.floor
import kotlin.math.min

/** Shared, bundled PDA1 map. The viewport worker prepares immutable drawing paths. */
internal object AtlasDetail {
    data class Label(val zoom: Int, val x: Int, val y: Int, val text: String)
    data class Cell(val shapes: List<Path>, val names: List<Label>)
    data class Placement(val col: Int, val row: Int, val cell: Cell)
    private val cache = LruCache<Int,Cell>(32)
    private var data: ByteArray? = null

    @Synchronized private fun read(context: Context, index: Int): Cell? {
        cache.get(index)?.let { return it }
        val bytes = data ?: context.assets.open("detail.atlas").use { it.readBytes() }.also {
            require(String(it,0,4,Charsets.US_ASCII)=="PDA1")
            data=it
        }
        val directory = ByteBuffer.wrap(bytes,4+index*4,8)
        val from = 4104 + directory.int
        val length = 4104 + directory.int - from
        if (length == 0) return null
        val source = ByteArrayInputStream(bytes,from,length)
        return DataInputStream(GZIPInputStream(source).buffered()).use { input ->
            fun num() = input.readUnsignedShort()
            val shapes = List(7) { layer ->
                val path = Path().apply { fillType=Path.FillType.EVEN_ODD }
                repeat(num()) {
                    val count = num()
                    path.moveTo(num().toFloat(),num().toFloat())
                    repeat(count-1) { path.lineTo(num().toFloat(),num().toFloat()) }
                    if (layer < 2) path.close()
                }
                path
            }
            val names = List(num()) {
                val z = input.readUnsignedByte()
                val x = num()
                val y = num()
                val name = ByteArray(input.readUnsignedByte())
                input.readFully(name)
                Label(z,x,y,String(name,Charsets.UTF_8))
            }
            Cell(shapes,names).also { cache.put(index,it) }
        }
    }

    fun load(context: Context, bounds: Bounds, zoom: Double, cancel: CancellationSignal): List<Placement> {
        if (zoom < 4) return emptyList()
        fun row(lat: Double) = min(31,floor(32 * Mercator.y(lat)).toInt())
        fun col(lon: Double) = min(31,floor(32 * Mercator.x(lon)).toInt())
        val end = col(bounds.east) + if (bounds.east < bounds.west) 32 else 0
        return buildList {
            for (y in row(bounds.north)..row(bounds.south)) for (x in col(bounds.west)..end) {
                cancel.throwIfCanceled()
                val column = x and 31
                read(context,32*y+column)?.let { add(Placement(column,y,it)) }
            }
        }
    }
}

internal class DetailPainter(private val density: Float, dark: Boolean) {
    private val colors = if (dark) intArrayOf(0xff294a45.toInt(),0xff244665.toInt(),
        0xff7c9e95.toInt(),0xff968f88.toInt(),0xff4489b0.toInt(),0xff91a3ae.toInt(),0xffdab059.toInt())
        else intArrayOf(0xfff7f6ed.toInt(),0xffb0dcec.toInt(),0xff83ae98.toInt(),0xffba9290.toInt(),
            0xff75bfe0.toInt(),0xffcfb99c.toInt(),0xffcf8736.toInt())
    private val ink = if (dark) 0xfff7f8f6.toInt() else 0xff284544.toInt()
    private val pen = Paint(Paint.ANTI_ALIAS_FLAG).apply { isFakeBoldText=true }
    private val widths = floatArrayOf(0f,0f,1f,.85f,1.15f,1.1f,1.75f)
    private val levels = intArrayOf(4,4,4,4,6,7,5)
    private data class Name(val x: Float,val y: Float,val label: AtlasDetail.Label)

    fun draw(c: Canvas,cells: List<AtlasDetail.Placement>,cx: Double,cy: Double,size: Double,zoom: Double) {
        val scale = (size / 32 / 32768).toFloat()
        val labels = mutableListOf<Name>()
        for ((col,row,cell) in cells) {
            val x = col / 32.0
            val left = ((x+kotlin.math.round(cx-x-1.0/64)-cx)*size+c.width/2).toFloat()
            val top = ((row/32.0-cy)*size+c.height/2).toFloat()
            c.save()
            c.translate(left,top)
            c.scale(scale,scale)
            cell.shapes.forEachIndexed { layer,path ->
                if (zoom >= levels[layer]) {
                    pen.color = colors[layer]
                    pen.style = if (layer<2) Paint.Style.FILL else Paint.Style.STROKE
                    pen.strokeWidth = widths[layer]*density/scale
                    c.drawPath(path,pen)
                }
            }
            c.restore()
            for (label in cell.names) {
                if (label.zoom > zoom) break
                val px = left+label.x*scale
                val py = top+label.y*scale
                if (px>=0 && px<c.width && py>=0 && py<c.height) labels.add(Name(px,py,label))
            }
        }
        val occupied = mutableListOf<RectF>()
        pen.style = Paint.Style.FILL
        for ((x,y,label) in labels.sortedBy { it.label.zoom }) {
            pen.textSize = density * if (label.zoom <= 5) 13 else 11
            val box = RectF(x-3*density,y-9*density,x+pen.measureText(label.text)+9*density,y+9*density)
            if (occupied.any { RectF.intersects(it,box) }) continue
            occupied.add(box)
            pen.color = colors[0]
            c.drawRoundRect(box,4*density,4*density,pen)
            pen.color = ink
            c.drawCircle(x,y,2*density,pen)
            c.drawText(label.text,x+5*density,y+4*density,pen)
        }
    }
}
