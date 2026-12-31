package com.pocketdrive.mobile.gallery

import android.content.Context
import android.content.res.ColorStateList
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import kotlin.math.roundToInt

internal class GalleryColors(context: Context) {
    val dark = (context.resources.configuration.uiMode and Configuration.UI_MODE_NIGHT_MASK) ==
        Configuration.UI_MODE_NIGHT_YES
    private fun color(day: String, night: String) = Color.parseColor(if (dark) night else day)

    val surface = color("#F7F8FD", "#10121C")
    val card = color("#FFFFFF", "#1B1E2C")
    val inset = color("#ECEEF7", "#292D40")
    val text = color("#191C31", "#F3F4FF")
    val secondary = color("#555C75", "#B1B8D2")
    val accent = color("#5046C7", "#BDB8FF")
    val onAccent = color("#FFFFFF", "#201961")
    val selected = color("#E7E5FF", "#373363")
    val line = color("#DFE2F0", "#35394B")
}

internal fun Context.dp(value: Int): Int =
    (resources.displayMetrics.density * value).roundToInt()

internal fun rounded(color: Int, radius: Int): GradientDrawable =
    GradientDrawable().apply { setColor(color); cornerRadius = radius.toFloat() }

internal fun ripple(color: Int, radius: Int, ink: Int) = RippleDrawable(
    ColorStateList.valueOf((ink and 0x00FFFFFF) or 0x30000000),
    rounded(color, radius), null,
)
