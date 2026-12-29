package com.pocketdrive.mobile.places

import android.app.AlertDialog
import android.view.*
import android.widget.*
import com.pocketdrive.mobile.R
import com.pocketdrive.mobile.gallery.dp

private const val PAGE = 60

internal fun MapPanel.sheet(f: PlaceFilter, offset: Int = 0, selection: MutableSet<Long> = linkedSetOf()) {
    work({
        val summary = select(f,"SELECT count(*),min(nullif(captured,0)),max(captured) FROM hits").use {
            it.moveToFirst()
            Triple(it.getInt(0),it.getLong(1),it.getLong(2))
        }
        summary to photos(f,offset,PAGE)
    }) { (summary,items) ->
        val (total,first,last) = summary
        if (items.isEmpty()) { note(s(R.string.map_no_results)); return@work }
        val box = column()
        val title = label("")
        box.addView(title)
        val dialog = AlertDialog.Builder(a).setView(box).create()
        fun close() = dialog.dismiss()
        fun chosen() = if (selection.isEmpty()) f else PlaceFilter(
            section=if (f.section==Section.CONFLICTS) Section.CONFLICTS else Section.ALL,ids=selection.toSet())
        val actions = action("") { close(); edits(chosen(),f.trip) }
        fun updateTitle() {
            actions.text = s(if (selection.isEmpty()) R.string.map_all_actions else R.string.map_actions)
            val range = a.getString(R.string.map_date_range,date(first),date(last))
            val summaryText = listOf(items.first().place,items.first().country,range)
                .filter(String::isNotBlank).joinToString(" · ")
            title.text = a.getString(R.string.map_page,offset+1,offset+items.size,total,selection.size,summaryText)
        }
        updateTitle()
        val grid = GridView(a).apply {
            numColumns = GridView.AUTO_FIT; columnWidth = a.dp(110)
            adapter = object: BaseAdapter() {
                override fun getCount() = items.size
                override fun getItem(i: Int) = items[i]
                override fun getItemId(i: Int) = items[i].id
                override fun getView(i: Int, recycled: View?, parent: ViewGroup): View {
                    val p = items[i]
                    val cell = column()
                    val image = ImageView(a).apply {
                        scaleType = ImageView.ScaleType.CENTER_CROP; contentDescription = p.name
                    }
                    cell.addView(image,LinearLayout.LayoutParams(-1,a.dp(96)))
                    thumbnail(p,{ dialog.isShowing }) { image.setImageBitmap(it) }
                    val badge = options(R.array.map_badges)[p.badge.ordinal]
                    cell.addView(CheckBox(a).apply {
                        setTextColor(colors.text); isChecked = selection.contains(p.id)
                        text = a.getString(R.string.map_caption,p.name,badge); maxLines = 3; textSize = 12f
                        setOnCheckedChangeListener { _, checked ->
                            if (checked) selection.add(p.id) else selection.remove(p.id)
                            updateTitle()
                        }
                    })
                    image.setOnClickListener { details(p) }
                    return cell
                }
            }
        }
        box.addView(row(
            actions,
            action(s(R.string.map_order)) { close(); sheet(f.copy(oldestFirst=!f.oldestFirst),0,selection) },
            action(s(R.string.map_previous)) { close(); sheet(f,(offset-PAGE).coerceAtLeast(0),selection) }.apply { isEnabled = offset>0 },
            action(s(R.string.map_next)) { close(); sheet(f,offset+PAGE,selection) }.apply { isEnabled = offset+PAGE<total },
            action(s(R.string.map_done)) { close() }
        ))
        box.addView(grid, LinearLayout.LayoutParams(-1,(a.resources.displayMetrics.heightPixels*.43).toInt()))
        dialogs.add(dialog)
        dialog.setOnDismissListener { dialogs.remove(dialog) }
        dialog.show()
        dialog.window?.setGravity(Gravity.BOTTOM)
        dialog.window?.setLayout(-1,-2)
    }
}

private fun MapPanel.details(p: PlacePhoto) {
    val point = p.point
    val info = listOf(p.name,date(p.captured),p.album,p.device,p.place,p.country,
        point?.display() ?: p.status,p.gps,options(R.array.map_badges)[p.badge.ordinal],p.remote?.locationName.orEmpty())
        .filter(String::isNotBlank).joinToString("\n")
    val f = PlaceFilter(section=Section.ALL,ids=setOf(p.id))
    choose(info,listOf(s(R.string.map_open),s(R.string.map_edit),s(R.string.map_copy),s(R.string.map_save))) {
        when(it) {
            0 -> {
                val media = p.localKey?.let(local)
                val session = panel.mapSession
                when {
                    media!=null -> { dismiss(); viewLocal(media) }
                    session==null -> note(s(R.string.map_connect))
                    p.badge==Badge.OFFLINE -> note(s(R.string.map_drive))
                    p.remote!=null && p.badge==Badge.REMOTE -> { dismiss(); panel.mapViewer.open(session,p.remote) }
                    else -> note(s(R.string.map_unavailable))
                }
            }
            1 -> { dismiss(); edits(f,null) }
            2 -> if (point!=null) { picked=point; note(point.display()) } else note(s(R.string.map_unavailable))
            3 -> if (point!=null) save(SavedPlace(0,p.place,point)) else note(s(R.string.map_unavailable))
        }
    }
}

private fun MapPanel.edits(f: PlaceFilter, trip: Long?) {
    if (f.section==Section.CONFLICTS) {
        work({ count(f) }) { n ->
            if (n==0) { note(s(R.string.map_no_results)); return@work }
            val choices = listOf(s(R.string.map_keep_phone),s(R.string.map_use_pc))
            choose(s(R.string.map_resolve)+" · "+n,choices) { index ->
                confirm(choices[index]+" · "+n) {
                    update { db.write { require(count(f)==n); resolve(f,index==0) } }
                }
            }
        }
        return
    }
    val actions = listOf(s(R.string.map_enter),s(R.string.map_pick),s(R.string.map_search),s(R.string.map_saved),
        s(R.string.map_paste),s(R.string.map_original),s(R.string.map_hide),s(R.string.map_remove),
        s(R.string.map_restore),s(R.string.map_new_trip),s(R.string.map_add))
    work({ count(f) }) { count ->
        choose("$count · "+s(R.string.map_actions),actions + if (trip!=null) listOf(
            s(R.string.map_subtract),s(R.string.map_rename),s(R.string.map_delete_trip),
            s(R.string.map_split),s(R.string.map_merge)) else emptyList()) {
            when(it) {
                0 -> form(s(R.string.map_enter),coordinates(map.center(),"")) { fields ->
                    assign(f,Point(fields[0].toDouble(),fields[1].toDouble()),fields[2])
                }
                1 -> { pendingEdit=f; note(s(R.string.map_hold)) }
                2 -> search(f)
                3 -> saved(f)
                4 -> picked?.let { p -> assign(f,p,"") } ?: note(s(R.string.map_copy))
                5 -> change(f,Edit.CLEAR,s(R.string.map_original))
                6 -> change(f,Edit.HIDDEN,s(R.string.map_hide))
                7 -> change(f,Edit.REMOVED,s(R.string.map_remove))
                8 -> restore(f)
                9 -> form(s(R.string.map_new_trip),listOf(s(R.string.map_name) to "")) { v -> update { createTrip(v[0],f) } }
                10 -> groups(GroupBy.TRIP,add=f)
                11 -> confirm(s(R.string.map_subtract)) { update { removeFromTrip(trip!!,f) } }
                12 -> form(s(R.string.map_rename),listOf(s(R.string.map_name) to "")) { v -> update { renameTrip(trip!!,v[0]) } }
                13 -> confirm(s(R.string.map_delete_trip)) { filter=PlaceFilter(); update { deleteTrip(trip!!) } }
                14 -> form(s(R.string.map_split),listOf(s(R.string.map_name) to "")) { v ->
                    val selected = f.copy(trip=trip)
                    update { db.write { createTrip(v.first(),selected); removeFromTrip(trip!!,selected) } }
                }
                15 -> groups(GroupBy.TRIP, merge=trip)
            }
        }
    }
}

private fun MapPanel.restore(f: PlaceFilter) {
    val session = panel.mapSession ?: return note(s(R.string.map_connect))
    if (f.source in listOf(MediaSource.DEVICE, MediaSource.LOCAL_ONLY)) return note(s(R.string.map_no_results))
    if (f.source==MediaSource.UNAVAILABLE) return note(s(R.string.map_drive))
    val target = f.copy(source=MediaSource.BACKUP_ONLY)
    work({ select(target,"SELECT count(*),max(id) FROM hits WHERE badge='REMOTE'").use {
        it.moveToFirst(); it.getInt(0) to it.getLong(1)
    } }) { (n,end) ->
        if (n==0) { note(s(R.string.map_drive)); return@work }
        confirm(s(R.string.map_restore)+" · "+n) {
            work(restoreBatch@{
                var restored = 0
                var after = 0L
                // A verified restore removes the item from BACKUP_ONLY. A numeric OFFSET
                // would skip the next page as soon as the gallery reconciles.
                while (restored < n && after < end) {
                    val page = select(target,"""SELECT * FROM hits WHERE badge='REMOTE' AND id>$after AND id<=$end
                        ORDER BY id LIMIT $PAGE""").rows { PhotoQuery.read(this) }
                    if (page.isEmpty()) break
                    for (item in page) {
                        if (panel.mapSession?.trusted != session.trusted || Thread.currentThread().isInterrupted ||
                            restored == n) return@restoreBatch restored
                        after = item.id
                        if (item.remote != null) {
                            try { panel.mapViewer.restore(session,item.remote); restored++ }
                            catch (_: java.io.IOException) { return@restoreBatch restored }
                        }
                    }
                }
                restored
            }) { restored -> scan(); note("$restored / $n") }
        }
    }
}

private fun MapPanel.coordinates(p: Point, name: String) = listOf(
    s(R.string.map_latitude) to p.lat.toString(),s(R.string.map_longitude) to p.lon.toString(),s(R.string.map_name) to name)

internal fun MapPanel.assign(f: PlaceFilter, point: Point, name: String) =
    change(f,Edit.MANUAL,s(R.string.map_edit)+" · "+point.display()+" "+name,point,name)

private fun MapPanel.change(f: PlaceFilter, action: Edit, title: String, point: Point? = null, name: String = "") {
    if (name.length>120 || name.any(Char::isISOControl)) return note(s(R.string.map_invalid))
    work({ preview(f) }) { preview ->
        if (preview.count==0) { note(s(R.string.map_no_results)); return@work }
        confirm(a.getString(R.string.map_confirm,preview.count,preview.existing,title)) {
            update {
                db.write {
                    require(preview(f)==preview)
                    edit(f,action,point,name)
                }
            }
        }
    }
}

private data class EditPreview(val count: Int, val existing: Int, val digest: List<Byte>)

/** Bind confirmation to the exact authorized rows. Equal counts can still represent a different selection. */
private fun Places.preview(f: PlaceFilter): EditPreview {
    val digest = java.security.MessageDigest.getInstance("SHA-256")
    val record = java.nio.ByteBuffer.allocate(24)
    var count = 0
    var existing = 0
    select(f,"SELECT id,lat,lon FROM hits ORDER BY id").use { rows ->
        while (rows.moveToNext()) {
            if (!rows.isNull(1)) existing++
            record.clear()
            record.putLong(rows.getLong(0)).putDouble(if (rows.isNull(1)) Double.NaN else rows.getDouble(1))
                .putDouble(rows.getDouble(2))
            digest.update(record.array())
            count++
        }
    }
    return EditPreview(count,existing,digest.digest().toList())
}

internal fun MapPanel.save(item: SavedPlace) {
    form(s(R.string.map_save),coordinates(item.point,item.name)+listOf(
        s(R.string.map_radius) to item.radius.toString(),s(R.string.map_icon) to item.icon)) {
        val next = item.copy(name=it[2],point=Point(it[0].toDouble(),it[1].toDouble()),radius=it[3].toDouble(),icon=it[4])
        update { save(next) }
    }
}

internal fun MapPanel.saved(assignTo: PlaceFilter? = null) {
    work({ saved() }) { items ->
        choose(s(R.string.map_saved),items.map { it.icon+" "+it.name }+s(R.string.map_save)) { n ->
            if (n==items.size) { save(SavedPlace(0,"",map.center())); return@choose }
            val p = items[n]
            if (assignTo!=null) assign(assignTo,p.point,p.name)
            else choose(p.name,listOf(s(R.string.map_photos),s(R.string.map_edit),s(R.string.map_delete))) {
                when(it) {
                    0 -> apply(filter.copy(near=p),true)
                    1 -> save(p)
                    2 -> confirm(s(R.string.map_delete)) { update { deleteSaved(p.id) } }
                }
            }
        }
    }
}
