package com.pocketdrive.mobile.places

import android.Manifest
import android.app.AlertDialog
import android.widget.*
import com.pocketdrive.mobile.R
import java.time.*

internal fun PlaceFilter.activeCount() = listOf(source!=MediaSource.ALL,text!="",album!="",device!="",
    country!="",state!="",district!="",city!="",name!="",gps!="",video!=null,start!=null,trip!=null,near!=null,day!="").count { it }

internal fun MapPanel.enable() {
    confirm(s(R.string.map_explain)) {
        Places.setIndexing(a,true)
        if (!Places.permitted(a)) {
            if (prefs.getBoolean("asked",false)) settings()
            else {
                prefs.edit().putBoolean("asked",true).apply()
                a.requestPermissions(arrayOf(Manifest.permission.ACCESS_MEDIA_LOCATION),1729)
            }
        }
        refresh()
    }
}

internal fun MapPanel.privacy() {
    val page = column()
    val dialog = AlertDialog.Builder(a).setTitle(s(R.string.map_privacy))
        .setView(ScrollView(a).apply { addView(page) }).setNegativeButton(android.R.string.cancel,null).present()
    fun button(title: String, block: () -> Unit) {
        page.addView(action(title) { dialog.dismiss(); block() })
    }
    val summary = label("")
    page.addView(summary)
    work({ stats() }) {
        summary.text = a.getString(R.string.map_progress,it.total,it.total-it.pending,it.gps,it.without,it.pending,it.denied,it.failed)
    }
    if (!Places.permitted(a)) button(s(R.string.map_denied)) { settings() }
    if (index) {
        button(s(R.string.map_pause)) { Places.setIndexing(a,false); refresh() }
        button(s(R.string.map_rescan)) { Places.refresh(a); refresh() }
        button(s(R.string.map_rebuild)) { Places.setIndexing(a,true,true); refresh() }
    } else button(s(R.string.map_enable)) { enable() }
    fun toggle(key: String, title: String, default: Boolean = true) {
        page.addView(CheckBox(a).apply {
            setTextColor(colors.text)
            text = title; isChecked = prefs.getBoolean(key,default)
            setOnCheckedChangeListener { _, checked ->
                prefs.edit().putBoolean(key,checked).apply()
                if (key == "timeline" && !checked) { drawLine=false; filter=PlaceFilter() }
                Places.refresh(a); refresh()
            }
        })
    }
    toggle("sync",s(R.string.map_share),false)
    toggle("identify",s(R.string.map_identify))
    toggle("timeline",s(R.string.map_timeline))
    toggle("trips",s(R.string.map_trips))
    button(s(R.string.map_sync_now)) {
        if (prefs.getBoolean("sync",false)) update { sync() } else note(s(R.string.map_share))
    }
    button(s(R.string.map_exclusions)) {
        work({ excluded() }) { blocked ->
            choose(s(R.string.map_exclusions),listOf(s(R.string.map_exclude))+blocked.map { "− $it" }) { n ->
                if (n==0) form(s(R.string.map_exclude),listOf(s(R.string.map_album) to "")) {
                    val album = it.first().also { v -> require(v.isNotBlank()) }; update { exclude(album,true) }
                } else update { exclude(blocked[n-1],false) }
            }
        }
    }
    button(s(R.string.map_clear_history)) { prefs.edit().remove("history").apply() }
    button(s(R.string.map_clear_cache)) { update { clearCache() } }
    button(s(R.string.map_clear_trips)) { confirm(s(R.string.map_clear_trips)) { update { clearTimeline() } } }
    button(s(R.string.map_clear)) {
        choose(s(R.string.map_clear),listOf(s(R.string.map_retain),s(R.string.map_erase))) {
            update { clear(it==0) }
        }
    }
}

internal fun MapPanel.filters() {
    val f = filter
    choose(s(R.string.map_filters)+" · "+f.activeCount(),listOf(
        options(R.array.map_source)[f.source.ordinal],options(R.array.map_kind)[when(f.video){null->0;false->1;true->2}],
        s(R.string.map_date),s(R.string.map_gps),s(R.string.map_album),s(R.string.map_device),s(R.string.map_country),
        s(R.string.map_city),s(R.string.map_state),s(R.string.map_district),s(R.string.map_region_city),
        s(R.string.map_clear_filters))) { n ->
        when(n) {
            0 -> choose(s(R.string.map_filters),options(R.array.map_source).toList()) { apply(f.copy(source=MediaSource.entries[it])) }
            1 -> choose(s(R.string.map_filters),options(R.array.map_kind).toList()) { apply(f.copy(video=listOf(null,false,true)[it])) }
            2 -> choose(s(R.string.map_date),options(R.array.map_dates).toList()) {
                val today = LocalDate.now()
                fun set(first: LocalDate?, last: LocalDate = today) {
                    fun LocalDate.ms() = atStartOfDay(ZoneId.systemDefault()).toInstant().toEpochMilli()
                    require(first == null || !last.isBefore(first))
                    apply(f.copy(start=first?.ms(),endExclusive=first?.let { last.plusDays(1).ms() },day=""))
                }
                if (it == 7) form(s(R.string.map_date),listOf(s(R.string.map_from) to "",s(R.string.map_to) to "")) {
                    v -> set(LocalDate.parse(v[0]),LocalDate.parse(v[1]))
                } else if (it==2) set(today.minusDays(1),today.minusDays(1))
                else set(listOf(null,today,null,today.minusDays(6),today.minusDays(29),today.withDayOfMonth(1),today.withDayOfYear(1))[it])
            }
            3 -> choose(s(R.string.map_gps),options(R.array.map_gps).toList()) { apply(f.copy(gps=listOf("","manual","exif","video","sync")[it])) }
            11 -> apply(PlaceFilter())
            else -> groups(listOf(GroupBy.ALBUM,GroupBy.DEVICE,GroupBy.COUNTRY,GroupBy.CITY,
                GroupBy.STATE,GroupBy.DISTRICT,GroupBy.CITY_BOUNDARY)[n-4])
        }
    }
}

internal fun MapPanel.search(assignTo: PlaceFilter? = null) {
    val history = prefs.getString("history","").orEmpty().lines().filter(String::isNotBlank)
    fun find(value: String) {
        prefs.edit().putString("history",(listOf(value)+history).distinct().take(8).joinToString("\n")).apply()
        val coords = value.split(',').map { it.trim().toDoubleOrNull() }
        val point = runCatching { if (coords.size == 2) Point(coords[0]!!,coords[1]!!) else null }.getOrNull()
        if (point != null) {
            if (assignTo == null) map.fit(Bounds(point.lat,point.lon,point.lat,point.lon)) else assign(assignTo,point,"")
            return
        }
        work({
            val towns = World.towns(a).values.asSequence().flatten().filter { it.name.contains(value,true) }.take(20).toList()
            val countries = World.countries(a).filter { it.name.contains(value,true) }.take(12)
            towns to countries
        }) { (towns,countries) ->
            val labels = if (assignTo==null) listOf(s(R.string.map_photos)+" · "+value) + countries.map { it.name } else emptyList()
            choose(s(R.string.map_search),labels + towns.map { it.name+", "+it.country }) {
                when {
                    it >= labels.size -> {
                        val town = towns[it-labels.size]
                        val p = town.point
                        if (assignTo != null) assign(assignTo,p,town.name)
                        else map.fit(Bounds(p.lat-.04,p.lon-.04,p.lat+.04,p.lon+.04))
                    }
                    it==0 -> apply(filter.copy(text=value),true)
                    else -> map.fit(countries[it-1].bounds)
                }
            }
        }
    }
    choose(s(R.string.map_search),listOf(s(R.string.map_query))+history+s(R.string.map_clear_history)) {
        when(it) {
            0 -> form(s(R.string.map_search),listOf(s(R.string.map_query) to "")) { v -> find(v.first().take(120)) }
            history.size+1 -> prefs.edit().remove("history").apply()
            else -> find(history[it-1])
        }
    }
}

internal fun MapPanel.browse() {
    val sections = options(R.array.map_sections)
    choose(s(R.string.map_browse),sections.toList()+listOf(s(R.string.map_places),s(R.string.map_saved),
        s(R.string.map_line),s(R.string.map_generate),s(R.string.map_offline),s(R.string.map_privacy))) {
        when(it-sections.size) {
            0 -> choose(s(R.string.map_places), options(R.array.map_groups).toList()) { n -> groups(GroupBy.entries[n]) }
            1 -> saved()
            2 -> { drawLine = !drawLine; refresh() }
            3 -> form(s(R.string.map_generate),listOf(s(R.string.map_gap) to "36",s(R.string.map_distance) to "500",
                s(R.string.map_duration) to "60",s(R.string.map_minimum) to "3")) { v ->
                val rules = TripRules(v[0].toInt(),v[1].toDouble(),v[2].toInt(),v[3].toInt())
                update { regenerate(rules) }
            }
            4 -> packages.show()
            5 -> privacy()
            else -> sheet(filter.copy(section=Section.entries[it]))
        }
    }
}

internal fun MapPanel.groups(by: GroupBy, offset: Int = 0, add: PlaceFilter? = null, merge: Long? = null) {
    val f = if (add != null || merge != null) PlaceFilter() else filter
    work({ groups(f,by,offset) }) { list ->
        if (list.isEmpty()) { note(s(R.string.map_no_results)); return@work }
        val labels = list.map { "${it.label}  ·  ${it.count}\n${date(it.first)} – ${date(it.last)}" }
        groupPicker(options(R.array.map_groups)[by.ordinal],labels,list) { index ->
            if (index==list.size) { groups(by,offset+100,add,merge); return@groupPicker }
            val group = list[index]
            val key = group.label
            if (merge!=null) {
                if (merge==group.trip) { note(s(R.string.map_invalid)); return@groupPicker }
                confirm(s(R.string.map_merge)+" · "+key) {
                    filter = PlaceFilter(trip=group.trip)
                    update {
                        db.write {
                            // A previous authorization may include inaccessible members.
                            // Leave those in the source grouping.
                            val source = PlaceFilter(trip=merge,section=Section.ALL)
                            addToTrip(group.trip!!,source)
                            removeFromTrip(merge,source)
                            val empty = db.rawQuery("SELECT 1 FROM place_member WHERE trip=? LIMIT 1",
                                arrayOf(merge.toString())).use { !it.moveToFirst() }
                            if (empty) deleteTrip(merge)
                        }
                    }
                }
                return@groupPicker
            }
            if (add != null) {
                confirm(s(R.string.map_add)+" · "+key) { update { addToTrip(group.trip!!,add) } }
                return@groupPicker
            }
            val next = when(by) {
                GroupBy.YEAR,GroupBy.MONTH,GroupBy.DAY -> f.copy(day=key,oldestFirst=true)
                GroupBy.TRIP -> f.copy(trip=group.trip,oldestFirst=true)
                GroupBy.COUNTRY -> f.copy(country=key)
                GroupBy.STATE -> f.copy(state=key)
                GroupBy.DISTRICT -> f.copy(district=key)
                GroupBy.CITY_BOUNDARY -> f.copy(city=key)
                GroupBy.ALBUM -> f.copy(album=key)
                GroupBy.DEVICE -> f.copy(device=key)
                GroupBy.MANUAL -> f.copy(name=key,gps="manual")
                else -> if (group.photo.place.isEmpty()) f.copy(country=key) else f.copy(name=key)
            }
            apply(next,true)
        }
    }
}

private fun MapPanel.groupPicker(title: String, labels: List<String>, rows: List<PlaceGroup>, select: (Int)->Unit) {
    val list = ListView(a)
    val dialog = AlertDialog.Builder(a).setTitle(title).setView(list)
        .setNegativeButton(android.R.string.cancel,null).present()
    list.adapter = object: BaseAdapter() {
        override fun getCount() = rows.size + if (rows.size==100) 1 else 0
        override fun getItem(position: Int) = rows.getOrNull(position)
        override fun getItemId(position: Int) = position.toLong()
        override fun getView(position: Int, convertView: android.view.View?, parent: android.view.ViewGroup): android.view.View {
            val row = getItem(position) ?: return label(s(R.string.map_next))
            val size = (60*a.resources.displayMetrics.density).toInt()
            val preview = ImageView(a).apply { scaleType=ImageView.ScaleType.CENTER_CROP }
            thumbnail(row.photo,{ dialog.isShowing }) { preview.setImageBitmap(it) }
            return LinearLayout(a).apply {
                setBackgroundColor(colors.card)
                addView(preview,LinearLayout.LayoutParams(size,size))
                addView(label(labels[position]))
            }
        }
    }
    list.setOnItemClickListener { _,_,i,_ -> dialog.dismiss(); select(i) }
}
