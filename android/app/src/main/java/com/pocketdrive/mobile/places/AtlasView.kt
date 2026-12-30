package com.pocketdrive.mobile.places

import android.content.Context
import android.graphics.*
import android.view.*
import com.pocketdrive.mobile.gallery.GalleryColors
import com.pocketdrive.mobile.gallery.dp
import kotlin.math.*

/** Screen coordinates are relative to the viewport centre, including at z22. */
internal class AtlasView(context: Context) : View(context) {
    private val colors = GalleryColors(context)
    private val pen = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
    private val path = Path().apply { fillType = Path.FillType.EVEN_ODD }
    private val target = RectF()
    private val badges = resources.getStringArray(com.pocketdrive.mobile.R.array.map_symbols)
    private val heat = Array(16) { step ->
        val k = step / 15f
        val radius = (24+32*k)*resources.displayMetrics.density
        radius to RadialGradient(0f,0f,radius, intArrayOf(if (k > .55f) 0xffffb000.toInt()
            else 0xff2255be.toInt(), 0x88326eb8.toInt(), Color.TRANSPARENT), null, Shader.TileMode.CLAMP)
    }
    private val density = resources.displayMetrics.density
    private val prefs = context.getSharedPreferences("atlas", Context.MODE_PRIVATE)
    private var cx = Double.fromBits(prefs.getLong("cx", .5.toBits()))
    private var cy = Double.fromBits(prefs.getLong("cy", .45.toBits()))
    var zoom = prefs.getFloat("zoom", 1f).toDouble()
        private set
    private val size get() = 256 * density * 2.0.pow(zoom)
    var changed = {}
    var select: (Marker) -> Unit = {}
    var pick: (Point) -> Unit = {}
    var region: (Bounds) -> Unit = {}
    var selectArea = false
    private var rectangle: RectF? = null
    var overview: List<World.Country> = emptyList()
    var detail = emptyList<AtlasDetail.Placement>()
    private val painter = DetailPainter(density,colors.dark)
    var markers = emptyList<Marker>()
    var tiles = emptyList<Tile>()
    var mode = 0
    var images = emptyMap<Long, Bitmap>()
    var sequence = emptyList<Point>()
    data class Key(val z: Int, val x: Int, val y: Int)
    data class Tile(val key: Key, val image: Bitmap, val levels: Int = 0) {
        // Keep the parent bitmap shared by siblings. A source rectangle costs
        // much less than allocating and scaling a separate bitmap per child.
        val crop: Rect? = if (levels == 0) null else {
            val mask = (1 shl levels) - 1
            val side = image.width shr levels
            val left = (key.x and mask) * side
            val top = (key.y and mask) * side
            Rect(left, top, left + side, top + side)
        }
    }
    private fun screenX(x: Double) = ((x - cx) * size + width / 2).toFloat()
    private fun screenY(y: Double) = ((y - cy) * size + height / 2).toFloat()
    private fun px(p: Point): Float {
        val x = Mercator.x(p.lon)
        return screenX(x + round(cx - x))
    }
    private fun py(p: Point) = screenY(Mercator.y(p.lat))
    private fun point(x: Float, y: Float) = Point(Mercator.lat(cy + (y - height / 2) / size),
        Mercator.lon(cx + (x - width / 2) / size))
    fun center() = point(width / 2f, height / 2f)
    fun bounds(r: RectF = RectF(0f, 0f, width.toFloat(), height.toFloat())): Bounds {
        val sw = point(r.left, r.bottom)
        val ne = point(r.right, r.top)
        return if (r.width() >= size) Bounds(sw.lat, -180.0, ne.lat, 180.0)
            else Bounds(sw.lat, sw.lon, ne.lat, ne.lon)
    }
    fun tileKeys(): List<Key> {
        val z = floor(zoom).toInt()
        val n = 1 shl z
        val dx = width / (size * 2)
        val dy = height / (size * 2)
        return buildList {
            for (x in floor((cx - dx) * n).toInt()..floor((cx + dx) * n).toInt())
                for (y in max(0, floor((cy - dy) * n).toInt())..min(n-1, floor((cy + dy) * n).toInt()))
                    if (size < 64) add(Key(z, x, y))
        }
    }
    fun fit(b: Bounds) {
        val span = Mercator.x(b.east) - Mercator.x(b.west) + if (b.west > b.east) 1 else 0
        cx = Mercator.x(b.west) + span / 2
        cy = (Mercator.y(b.north) + Mercator.y(b.south)) / 2
        zoom = log2(min(width / max(span, 1e-6), height / max(Mercator.y(b.south) -
            Mercator.y(b.north), 1e-6)) / (300 * density)).coerceIn(0.0, 17.0)
        move()
    }
    fun zoomBy(delta: Double, x: Float = width / 2f, y: Float = height / 2f) {
        val before = 1 / size
        zoom = (zoom + delta).coerceIn(0.0, 22.0)
        cx += (x - width / 2) * (before - 1 / size)
        cy += (y - height / 2) * (before - 1 / size)
        move()
    }
    private fun move() {
        cx -= floor(cx)
        cy = cy.coerceIn(0.0, 1.0)
        invalidate()
        changed()
    }
    fun persist() {
        prefs.edit().putLong("cx",cx.toBits()).putLong("cy",cy.toBits()).putFloat("zoom",zoom.toFloat()).apply()
    }
    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) { post { changed() } }
    private val scale = ScaleGestureDetector(context, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
        override fun onScale(d: ScaleGestureDetector): Boolean {
            zoomBy(log2(d.scaleFactor.toDouble()), d.focusX, d.focusY)
            return true
        }
    })
    private var tapped: Marker? = null
    init {
        isClickable = true
        isFocusable = true
        contentDescription = context.getString(com.pocketdrive.mobile.R.string.map_viewport)
    }
    private val gestures = GestureDetector(context, object : GestureDetector.SimpleOnGestureListener() {
        override fun onDown(e: MotionEvent) = true
        override fun onScroll(e: MotionEvent?, current: MotionEvent, dx: Float, dy: Float): Boolean {
            if (!scale.isInProgress) { cx += dx / size; cy += dy / size; move() }
            return true
        }
        override fun onDoubleTap(e: MotionEvent): Boolean { zoomBy(1.0, e.x, e.y); return true }
        override fun onLongPress(e: MotionEvent) = pick(point(e.x, e.y))
        override fun onSingleTapConfirmed(e: MotionEvent): Boolean {
            tapped = markers.minByOrNull { hypot(px(it.point)-e.x, py(it.point)-e.y) }?.takeIf {
                hypot(px(it.point)-e.x, py(it.point)-e.y) <= context.dp(32)
            }
            return tapped == null || performClick()
        }
    })
    override fun performClick(): Boolean {
        super.performClick()
        val marker = tapped
        tapped = null
        // Keyboard and accessibility activation have no pointer. Offer the
        // visible gallery, with individually labelled items and actions.
        if (marker == null) region(bounds()) else select(marker)
        return true
    }
    // GestureDetector calls performClick after ruling out a double tap.
    @android.annotation.SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(e: MotionEvent): Boolean {
        if (selectArea) {
            if (e.actionMasked == MotionEvent.ACTION_DOWN) rectangle = RectF(e.x, e.y, e.x, e.y)
            rectangle?.let {
                it.right = e.x; it.bottom = e.y
                if (e.actionMasked == MotionEvent.ACTION_UP || e.actionMasked == MotionEvent.ACTION_CANCEL) {
                    it.sort(); rectangle = null; selectArea = false
                    if (e.actionMasked == MotionEvent.ACTION_UP) region(bounds(it))
                }
            }
            invalidate()
        } else {
            scale.onTouchEvent(e)
            gestures.onTouchEvent(e)
        }
        return true
    }
    override fun onDraw(c: Canvas) {
        c.drawColor(if (colors.dark) 0xff142939.toInt() else 0xffd8ebef.toInt())
        pen.style = Paint.Style.FILL
        val half = width / (size * 2)
        if (zoom >= 4 && detail.isNotEmpty()) painter.draw(c,detail,cx,cy,size,zoom)
        else for (wrap in floor(cx-half).toInt()..floor(cx+half).toInt()) for (country in overview) {
            val b = country.bounds
            val left = screenX(Mercator.x(b.west)+wrap)
            val right = screenX(Mercator.x(b.east)+wrap)
            val top = screenY(Mercator.y(b.north))
            val bottom = screenY(Mercator.y(b.south))
            if (right < 0 || left > width || bottom < 0 || top > height) continue
            path.rewind()
            for (ring in country.rings) {
                ring.forEachIndexed { i, p ->
                    val x = screenX(Mercator.x(p.lon)+wrap)
                    if (i == 0) path.moveTo(x, py(p)) else path.lineTo(x, py(p))
                }
                path.close()
            }
            pen.color = if (colors.dark) 0xff324c42.toInt() else 0xfff7f6ed.toInt()
            pen.style = Paint.Style.FILL; c.drawPath(path, pen)
            pen.style = Paint.Style.STROKE; pen.strokeWidth = density; pen.color = colors.secondary
            c.drawPath(path, pen)
            pen.style = Paint.Style.FILL; pen.textSize = 11 * density; pen.textAlign = Paint.Align.CENTER
            if (right-left > pen.measureText(country.name) && bottom-top > 20*density)
                c.drawText(country.name, (left+right)/2, (top+bottom)/2, pen)
        }
        pen.alpha = 255
        for (tile in tiles) {
            val key = tile.key
            val n = (1 shl key.z).toDouble()
            target.set(screenX(key.x/n), screenY(key.y/n),screenX((key.x+1)/n),screenY((key.y+1)/n))
            c.drawBitmap(tile.image, tile.crop, target, pen)
        }
        pen.strokeWidth = 2 * density; pen.color = colors.accent
        sequence.zipWithNext { a, b ->
            if (abs(px(a)-px(b)) <= size/2) c.drawLine(px(a),py(a),px(b),py(b),pen)
        }
        val peak = markers.maxOfOrNull { it.count } ?: 1
        for (m in markers) {
            val x = px(m.point); val y = py(m.point)
            pen.style = Paint.Style.FILL
            if (mode == 2) {
                val k = sqrt(m.count.toFloat() / peak)
                val (radius,shader) = heat[(k*15).roundToInt()]
                pen.shader = shader
                c.save(); c.translate(x,y); c.drawCircle(0f,0f,radius,pen); c.restore()
                pen.shader = null
                continue
            }
            val r = density * if (mode == 1) 13 else 22
            pen.color = Color.WHITE; c.drawCircle(x,y,r+2*density,pen)
            pen.color = when(m.badge) {
                Badge.BOTH -> 0xff146241; Badge.LOCAL -> 0xff1659a1; Badge.REMOTE -> 0xffa13e00
                Badge.MIXED -> 0xff604499; else -> 0xff42484f
            }.toInt()
            c.drawCircle(x,y,r,pen)
            val image = images[m.photo.id]
            if (image != null) {
                path.rewind(); path.addCircle(x,y,r-3*density,Path.Direction.CW)
                c.save(); c.clipPath(path)
                target.set(x-r,y-r,x+r,y+r)
                c.drawBitmap(image,null,target,pen); c.restore()
            }
            pen.textAlign = Paint.Align.CENTER; pen.textSize = 11*density
            val text = badges[m.badge.ordinal] + m.count
            val w = pen.measureText(text)/2 + 5*density
            c.drawRoundRect(x-w,y+r-12*density,x+w,y+r+5*density,7*density,7*density,pen)
            pen.color = Color.WHITE; c.drawText(text,x,y+r,pen)
        }
        rectangle?.let {
            pen.color = colors.accent; pen.style = Paint.Style.STROKE
            c.drawRect(min(it.left,it.right),min(it.top,it.bottom),max(it.left,it.right),max(it.top,it.bottom),pen)
        }
    }
}
