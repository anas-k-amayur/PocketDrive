package com.pocketdrive.mobile.gallery

import android.content.Context
import android.view.MotionEvent
import android.view.View
import android.view.ViewConfiguration
import android.widget.FrameLayout
import kotlin.math.abs
import kotlin.math.min

/** Intercept only deliberate single-finger drags. Taps and pinch/pan stay with the media. */
internal class SwipeFrame(
    context: Context,
    private val canSwipe: (MotionEvent) -> Boolean,
    private val canNavigate: (Int) -> Boolean,
    private val navigate: (Int) -> Unit,
    private val dismiss: (() -> Unit)? = null,
    private val content: View? = null,
) : FrameLayout(context) {
    private enum class Drag { UNDECIDED, PAGE, DISMISS, IGNORE }

    private val slop = ViewConfiguration.get(context).scaledTouchSlop
    private var drag = Drag.IGNORE
    private var startX = 0f
    private var startY = 0f

    private val page get() = content ?: this

    fun enter(direction: Int) = with(page) {
        animate().cancel()
        translationX = direction * width * 0.28f
        settle()
    }

    private fun settle() {
        page.animate().translationX(0f).translationY(0f).alpha(1f).setDuration(180).start()
    }

    override fun onInterceptTouchEvent(event: MotionEvent): Boolean = track(event)

    // Letterboxing around VideoView may receive touches directly.
    override fun onTouchEvent(event: MotionEvent): Boolean {
        track(event)
        return true
    }

    private fun track(event: MotionEvent): Boolean {
        // Local coordinates move with the frame during a drag.
        val dx = event.rawX - startX
        val dy = event.rawY - startY
        val direction = if (dx < 0) 1 else -1
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                page.animate().cancel()
                page.translationX = 0f
                page.translationY = 0f
                page.alpha = 1f
                startX = event.rawX
                startY = event.rawY
                drag = if (canSwipe(event)) Drag.UNDECIDED else Drag.IGNORE
            }
            MotionEvent.ACTION_POINTER_DOWN, MotionEvent.ACTION_CANCEL -> {
                drag = Drag.IGNORE
                settle()
            }
            MotionEvent.ACTION_MOVE -> {
                if (drag == Drag.UNDECIDED && maxOf(abs(dx), abs(dy)) > slop) {
                    drag = when {
                        !canSwipe(event) -> Drag.IGNORE
                        abs(dx) > abs(dy) * 1.4f -> Drag.PAGE
                        dismiss != null && dy > abs(dx) * 1.4f -> Drag.DISMISS
                        else -> Drag.IGNORE
                    }
                }
                when (drag) {
                    Drag.PAGE -> page.translationX = if (canNavigate(direction)) dx else dx * 0.15f
                    Drag.DISMISS -> {
                        page.translationY = dy.coerceAtLeast(0f)
                        page.alpha = 1f - (page.translationY / height.coerceAtLeast(1)).coerceAtMost(0.6f)
                    }
                    else -> Unit
                }
            }
            MotionEvent.ACTION_UP -> {
                when (drag) {
                    Drag.PAGE -> if (canNavigate(direction) && abs(dx) > min(width * 0.2f, context.dp(96).toFloat())) {
                        navigate(direction)
                    } else settle()
                    Drag.DISMISS -> if (dy > min(height * 0.24f, context.dp(120).toFloat())) dismiss?.invoke() else settle()
                    else -> Unit
                }
                drag = Drag.IGNORE
            }
        }
        return drag == Drag.PAGE || drag == Drag.DISMISS
    }
}
