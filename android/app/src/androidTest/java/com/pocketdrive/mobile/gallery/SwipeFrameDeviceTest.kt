package com.pocketdrive.mobile.gallery

import android.view.MotionEvent
import android.view.View
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class SwipeFrameDeviceTest {
    @Test fun pagingRespectsChildrenAndBounds() = InstrumentationRegistry.getInstrumentation().runOnMainSync {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        var page = 0
        var dismissals = 0
        var locked = false
        var cancels = 0
        val frame = SwipeFrame(context, { !locked }, { page + it in 0..1 }, { page += it }, { dismissals++ })
        frame.addView(object : View(context) {
            override fun onTouchEvent(event: MotionEvent): Boolean {
                if (event.actionMasked == MotionEvent.ACTION_CANCEL) cancels++
                return true
            }
        })
        val side = context.dp(400)
        val exact = View.MeasureSpec.makeMeasureSpec(side, View.MeasureSpec.EXACTLY)
        frame.measure(exact, exact)
        frame.layout(0, 0, side, side)

        fun drag(x: Int, y: Int, end: Int = MotionEvent.ACTION_UP) {
            fun send(action: Int, time: Long, dx: Int, dy: Int) {
                val event = MotionEvent.obtain(0L, time, action, context.dp(200 + dx).toFloat(),
                    context.dp(200 + dy).toFloat(), 0)
                try { frame.dispatchTouchEvent(event) } finally { event.recycle() }
            }
            send(MotionEvent.ACTION_DOWN, 0, 0, 0)
            send(MotionEvent.ACTION_MOVE, 100, x / 2, y / 2)
            send(MotionEvent.ACTION_MOVE, 200, x, y)
            send(end, 300, x, y)
        }

        locked = true
        drag(-160, 0)
        drag(0, 150)
        locked = false
        drag(-130, 130)
        drag(0, -155)
        assertEquals(0, cancels)
        assertEquals(0, page)
        assertEquals(0, dismissals)
        drag(-140, 0, MotionEvent.ACTION_CANCEL)
        drag(-40, 0)
        drag(140, 0)
        assertEquals(0, page)
        drag(-140, 10)
        assertEquals(1, page)
        drag(-150, 0)
        assertEquals(1, page)
        drag(140, 0)
        assertEquals(0, page)
        drag(0, 50)
        assertEquals(0, dismissals)
        drag(0, 140)
        assertEquals(1, dismissals)
    }
}
