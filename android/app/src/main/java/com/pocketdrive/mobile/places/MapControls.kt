package com.pocketdrive.mobile.places

import android.app.Activity
import android.app.AlertDialog
import android.app.Dialog
import android.content.DialogInterface
import android.view.*
import android.widget.*
import com.pocketdrive.mobile.R
import com.pocketdrive.mobile.gallery.*

internal open class MapControls(val a: Activity) {
    val colors = GalleryColors(a)
    val dialogs = mutableSetOf<Dialog>()
    fun s(id: Int) = a.getString(id)
    fun options(id: Int) = a.resources.getStringArray(id)
    fun note(text: String) = Toast.makeText(a,text,Toast.LENGTH_LONG).show()
    fun label(value: String) = TextView(a).apply {
        text = value; textSize = 14f; setTextColor(colors.text); setPadding(a.dp(9),a.dp(5),a.dp(9),a.dp(5))
    }
    fun action(value: String, click: () -> Unit) = label(value).apply {
        minHeight = a.dp(48)
        minWidth = a.dp(48)
        gravity = Gravity.CENTER
        isFocusable = true
        setTextColor(colors.accent)
        background = android.graphics.drawable.InsetDrawable(
            ripple(colors.selected, a.dp(20), colors.accent), 0, a.dp(4), 0, a.dp(4),
        )
        setPadding(a.dp(14), a.dp(6), a.dp(14), a.dp(6))
        setOnClickListener { click() }
        layoutParams = LinearLayout.LayoutParams(-2, -2).apply { setMargins(a.dp(3), 0, a.dp(3), 0) }
    }
    fun column() = LinearLayout(a).apply { orientation = LinearLayout.VERTICAL; setBackgroundColor(colors.card) }
    fun row(vararg controls: View) = HorizontalScrollView(a).apply {
        isHorizontalScrollBarEnabled = false
        addView(LinearLayout(a).apply { controls.forEach { addView(it) } })
    }
    fun AlertDialog.Builder.present() = show().also { d ->
        dialogs.add(d)
        d.setOnDismissListener { dialogs.remove(d) }
    }
    fun choose(title: String, labels: List<String>, select: (Int) -> Unit) {
        AlertDialog.Builder(a).setTitle(title).setItems(labels.toTypedArray()) { _, i -> select(i) }
            .setNegativeButton(android.R.string.cancel,null).present()
    }
    fun confirm(message: String, ok: () -> Unit) {
        AlertDialog.Builder(a).setMessage(message).setPositiveButton(android.R.string.ok) { _, _ -> ok() }
            .setNegativeButton(android.R.string.cancel,null).present()
    }
    fun form(title: String, fields: List<Pair<String,String>>, submit: (List<String>) -> Unit) {
        val box = column()
        val inputs = fields.map { (name, initial) ->
            box.addView(label(name))
            EditText(a).apply {
                setSingleLine(); setText(initial); setTextColor(colors.text)
                importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
                box.addView(this)
            }
        }
        AlertDialog.Builder(a).setTitle(title).setView(ScrollView(a).apply { addView(box) })
            .setPositiveButton(android.R.string.ok) { _, _ ->
                runCatching { submit(inputs.map { it.text.toString().trim() }) }
                    .onFailure { note(s(R.string.map_invalid)) }
            }.setNegativeButton(android.R.string.cancel,null).present()
    }
    fun dismiss() = dialogs.toList().forEach(Dialog::dismiss)
}
