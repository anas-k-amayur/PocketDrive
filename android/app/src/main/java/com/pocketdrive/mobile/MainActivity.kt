package com.pocketdrive.mobile

import android.Manifest
import android.annotation.SuppressLint
import android.app.Activity
import android.app.AlertDialog
import android.app.RecoverableSecurityException
import android.content.ClipData
import android.content.Intent
import android.content.pm.PackageManager
import android.content.res.Configuration
import android.database.ContentObserver
import android.graphics.Typeface
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.CancellationSignal
import android.os.Handler
import android.os.Looper
import android.provider.MediaStore
import android.provider.Settings
import android.view.Gravity
import android.view.MotionEvent
import android.view.ScaleGestureDetector
import android.view.View
import android.view.ViewGroup
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.widget.FrameLayout
import android.widget.HorizontalScrollView
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.Switch
import android.widget.TextView
import android.widget.Toast
import android.window.OnBackInvokedCallback
import android.window.OnBackInvokedDispatcher
import androidx.recyclerview.widget.GridLayoutManager
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import com.pocketdrive.mobile.gallery.FolderSelectionState
import com.pocketdrive.mobile.gallery.GalleryColors
import com.pocketdrive.mobile.gallery.GalleryGrid
import com.pocketdrive.mobile.gallery.LocalMedia
import com.pocketdrive.mobile.gallery.MediaCatalog
import com.pocketdrive.mobile.gallery.MediaViewer
import com.pocketdrive.mobile.gallery.Thumbnails
import com.pocketdrive.mobile.gallery.dp
import com.pocketdrive.mobile.gallery.rounded
import com.pocketdrive.mobile.places.MapPanel
import com.pocketdrive.mobile.places.Places
import com.pocketdrive.mobile.places.privacy
import java.util.concurrent.Executors
import java.util.concurrent.Future

@Suppress("DEPRECATION", "OVERRIDE_DEPRECATION")
class MainActivity : Activity() {
    private enum class Tab(val title: String) {
        PHOTOS("Photos"), ALBUMS("Albums"), MAP(""), BACKUP("Backup"), SETTINGS("Settings"),
    }
    private enum class Filter(val title: String) {
        ALL("All media"), PHOTOS("Photos only"), VIDEOS("Videos only"), BACKED("Backed up"),
        UNBACKED("Not backed up"), PENDING("Pending backup"), FAILED("Failed backup"),
    }

    private lateinit var colors: GalleryColors
    private lateinit var shell: FrameLayout
    private lateinit var main: LinearLayout
    private lateinit var body: FrameLayout
    private lateinit var navigation: LinearLayout
    private lateinit var thumbnails: Thumbnails
    private lateinit var catalog: MediaCatalog
    private lateinit var panel: BackupPanel
    private lateinit var mapPanel: MapPanel
    private lateinit var grid: RecyclerView
    private lateinit var gridAdapter: GalleryGrid
    private lateinit var gridLayout: GridLayoutManager
    private lateinit var selectionBar: LinearLayout
    private lateinit var folderProgressBar: LinearLayout
    private lateinit var folderTitleLabel: TextView
    private lateinit var folderExcludedBadge: TextView
    private lateinit var folderSelectButton: TextView
    private lateinit var folderBackupButton: TextView
    private lateinit var permissionBar: LinearLayout
    private lateinit var filters: LinearLayout
    private lateinit var empty: TextView
    private var albumAdapter: AlbumAdapter? = null
    private var viewer: MediaViewer? = null
    private var pendingDelete: Uri? = null
    private var unregisterBackGesture: (() -> Unit)? = null

    private val handler = Handler(Looper.getMainLooper())
    private val queryWorker = Executors.newSingleThreadExecutor()
    private var queryTask: Future<*>? = null
    private var querySignal: CancellationSignal? = null
    private var queryGeneration = 0
    private var library = emptyList<LocalMedia>()
    private var visible = emptyList<LocalMedia>()
    private var scanning = false
    private var readFailed = false
    private var tab = Tab.PHOTOS
    private var filter = Filter.ALL
    private var album: Pair<String, String>? = null
    private var columns = 3
    private var destroyed = false
    private val selectionState = FolderSelectionState()
    private val preferences by lazy { getSharedPreferences("gallery_ui", MODE_PRIVATE) }
    private val scheduledScan = Runnable { scan() }
    private val refreshStatus = Runnable {
        if (::panel.isInitialized && !destroyed) {
            viewer?.updateDetails()
            if (tab == Tab.PHOTOS) refreshPhotos()
            else if (tab == Tab.ALBUMS) refreshAlbums()
            mapPanel.connectionChanged()
        }
    }
    private val mediaObserver = object : ContentObserver(handler) {
        override fun onChange(selfChange: Boolean, uri: Uri?) {
            handler.removeCallbacks(scheduledScan)
            handler.postDelayed(scheduledScan, 400)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        colors = GalleryColors(this)
        catalog = MediaCatalog(this)
        thumbnails = Thumbnails(this)
        columns = preferences.getInt("columns", 3).coerceIn(2, 6)
        panel = BackupPanel(this)
        mapPanel = MapPanel(this, panel, { key -> library.firstOrNull { it.key == key } },
            { showViewer(it, listOf(it)) }, ::openPermissionSettings, ::scan, { showTab(Tab.MAP) })
        mapPanel.restoreState(savedInstanceState)
        val root = FrameLayout(this)
        shell = root
        shell.setBackgroundColor(colors.surface)
        shell.setOnApplyWindowInsetsListener { _, insets ->
            if (Build.VERSION.SDK_INT >= 30) {
                val safe = insets.getInsets(WindowInsets.Type.systemBars() or WindowInsets.Type.displayCutout())
                shell.setPadding(safe.left, safe.top, safe.right, safe.bottom)
            } else {
                shell.setPadding(
                    insets.systemWindowInsetLeft, insets.systemWindowInsetTop,
                    insets.systemWindowInsetRight, insets.systemWindowInsetBottom,
                )
            }
            insets
        }
        main = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        shell.addView(main, FrameLayout.LayoutParams(-1, -1))
        val brand = label("PocketDrive", 26, bold = true).apply {
            setPadding(dp(16), dp(12), dp(16), dp(4))
            isAccessibilityHeading = true
        }
        main.addView(brand)
        main.addView(panel.header, LinearLayout.LayoutParams(-1, -2).apply {
            setMargins(dp(12), 0, dp(12), dp(4))
        })
        body = FrameLayout(this)
        main.addView(body, LinearLayout.LayoutParams(-1, 0, 1f))
        navigation = LinearLayout(this).apply {
            setBackgroundColor(colors.card)
            setPadding(dp(5), dp(4), dp(5), dp(4))
        }
        main.addView(navigation, LinearLayout.LayoutParams(-1, -2))
        setContentView(root)
        showTab(if (savedInstanceState?.getBoolean("map") == true) Tab.MAP else Tab.PHOTOS)
        panel.onChanged = {
            handler.removeCallbacks(refreshStatus)
            handler.postDelayed(refreshStatus, 160)
        }
        panel.onMediaRestored = {
            handler.post { if (!destroyed) scan() }
        }
        panel.start()
        contentResolver.registerContentObserver(Uri.parse("content://${MediaStore.AUTHORITY}"), true, mediaObserver)
        if (!hasLibraryAccess() && !preferences.getBoolean("asked_media", false)) {
            handler.post { requestLibraryAccess() }
        }
    }

    override fun onResume() {
        super.onResume()
        mapPanel.resume()
        Places.refresh(this)
        scan()
        panel.resume()
    }

    override fun onPause() {
        mapPanel.pause()
        viewer?.pause()
        super.onPause()
    }

    override fun onStop() {
        panel.stop()
        super.onStop()
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        if (tab == Tab.PHOTOS) grid.post { refreshPhotos() }
    }

    private fun scan() {
        if (destroyed) return
        val generation = ++queryGeneration
        querySignal?.cancel()
        queryTask?.cancel(true)
        scanning = true
        readFailed = false
        if (library.isEmpty() && tab == Tab.PHOTOS) refreshPhotos()
        val signal = CancellationSignal()
        querySignal = signal
        queryTask = queryWorker.submit {
            val result = runCatching { catalog.scan(signal) }
            handler.post {
                if (destroyed || generation != queryGeneration) return@post
                scanning = false
                readFailed = result.isFailure
                library = result.getOrDefault(emptyList())
                val keys = library.mapTo(hashSetOf()) { it.key }
                selectionState.retainExisting(keys)
                if (viewer?.mediaKey?.let { it !in keys } == true) closeViewer()
                onLibraryChanged()
            }
        }
    }

    private fun onLibraryChanged() {
        mapPanel.libraryChanged()
        if (tab == Tab.PHOTOS) {
            refreshPermissions()
            refreshPhotos()
        } else if (tab == Tab.ALBUMS) refreshAlbums()
    }

    private fun showTab(next: Tab) {
        mapPanel.detach()
        if (tab != next) selectionState.resetForTabChange()
        tab = next
        albumAdapter = null
        body.removeAllViews()
        navigation.removeAllViews()
        for (entry in Tab.entries) {
            val active = entry == tab
            navigation.addView(action(if (entry == Tab.MAP) getString(R.string.map_tab) else entry.title, active) { showTab(entry) },
                LinearLayout.LayoutParams(0, dp(48), 1f).apply { setMargins(dp(2), 0, dp(2), 0) })
        }
        when (next) {
            Tab.PHOTOS -> buildPhotos()
            Tab.ALBUMS -> buildAlbums()
            Tab.MAP -> mapPanel.attach(body)
            Tab.BACKUP -> body.addView(panel.dashboard(), FrameLayout.LayoutParams(-1, -1))
            Tab.SETTINGS -> buildSettings()
        }
        updateBackGesture()
    }

    private fun buildPhotos() {
        val page = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        selectionState.onFolderChanged(album?.first)
        folderTitleLabel = label("", 19, bold = true).apply { isAccessibilityHeading = true }
        folderExcludedBadge = label("Excluded", 11, bold = true).apply {
            setPadding(dp(7), dp(2), dp(7), dp(2))
            setTextColor(0xFFFFFFFF.toInt())
            background = rounded(0xFFA14F10.toInt(), dp(8))
            visibility = View.GONE
        }
        folderSelectButton = action("Select") {
            if (selectionState.isActive) selectionState.exitSelectionMode() else selectionState.enterSelectionMode()
            refreshSelection()
            gridAdapter.refreshBadges()
        }
        folderBackupButton = action("Back up folder", true) {
            val activeAlbum = album ?: return@action
            val folderItems = library.filter { it.albumKey == activeAlbum.first }
            panel.backupFolder(activeAlbum.first, activeAlbum.second, folderItems)
        }
        val galleryTitle = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(12), dp(4), dp(12), 0)
            addView(LinearLayout(this@MainActivity).apply {
                orientation = LinearLayout.HORIZONTAL
                gravity = Gravity.CENTER_VERTICAL
                addView(folderTitleLabel)
                addView(folderExcludedBadge, LinearLayout.LayoutParams(-2, -2).apply { setMargins(dp(8), 0, 0, 0) })
            }, LinearLayout.LayoutParams(0, -2, 1f))
            if (album != null) addView(action("All photos") {
                album = null
                selectionState.onFolderChanged(null)
                showTab(Tab.PHOTOS)
            }.apply { setPadding(dp(8), 0, dp(8), 0) })
            addView(action("Grid") { chooseDensity() }.apply {
                contentDescription = "Choose grid density"
                setPadding(dp(8), 0, dp(8), 0)
            })
        }
        page.addView(galleryTitle)
        val folderActionsRow = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(12), dp(4), dp(12), dp(2))
            addView(folderSelectButton, LinearLayout.LayoutParams(-2, dp(40)).apply { setMargins(0, 0, dp(6), 0) })
            if (album != null) {
                addView(folderBackupButton, LinearLayout.LayoutParams(-2, dp(40)).apply { setMargins(0, 0, dp(6), 0) })
            }
        }
        page.addView(folderActionsRow)
        folderProgressBar = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(dp(12), dp(2), dp(12), dp(2))
            visibility = View.GONE
        }
        page.addView(folderProgressBar)
        permissionBar = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(12), 0, dp(12), 0)
        }
        page.addView(permissionBar)
        selectionBar = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(12), dp(2), dp(12), dp(4))
        }
        page.addView(selectionBar)
        val scroller = HorizontalScrollView(this).apply {
            isHorizontalScrollBarEnabled = false
            clipToPadding = false
            setPadding(dp(10), dp(3), dp(10), dp(4))
        }
        filters = LinearLayout(this)
        scroller.addView(filters)
        page.addView(scroller)
        grid = RecyclerView(this).apply { clipToPadding = false; setPadding(dp(2), 0, dp(2), dp(4)) }
        gridAdapter = GalleryGrid(this, colors, thumbnails, panel::status, selectionState::isSelected,
            open = { if (!selectionState.isActive) showViewer(it) else toggleSelection(it) }, select = ::toggleSelection)
        gridLayout = GridLayoutManager(this, columns).apply {
            spanSizeLookup = object : GridLayoutManager.SpanSizeLookup() {
                override fun getSpanSize(position: Int) = if (gridAdapter.isHeading(position)) columns else 1
            }
        }
        grid.layoutManager = gridLayout
        grid.adapter = gridAdapter
        grid.itemAnimator = null
        enableGridPinch()
        empty = label("", 15, secondary = true).apply {
            gravity = Gravity.CENTER
            setPadding(dp(24), dp(20), dp(24), dp(20))
        }
        page.addView(FrameLayout(this).apply {
            addView(grid, FrameLayout.LayoutParams(-1, -1))
            addView(empty, FrameLayout.LayoutParams(-1, -1))
        }, LinearLayout.LayoutParams(-1, 0, 1f))
        body.addView(page, FrameLayout.LayoutParams(-1, -1))
        refreshPermissions()
        refreshFilters()
        refreshPhotos()
        grid.post { if (tab == Tab.PHOTOS) refreshPhotos() }
    }

    private fun refreshPermissions() {
        permissionBar.removeAllViews()
        if (hasFullLibraryAccess()) return
        val title = if (hasLibraryAccess()) "Manage accessible media" else "Allow photo and video access"
        permissionBar.addView(action(title) { requestLibraryAccess() })
    }

    private fun refreshFilters() {
        filters.removeAllViews()
        for (choice in Filter.entries) filters.addView(
            action(choice.title, choice == filter) {
                filter = choice
                refreshFilters()
                refreshPhotos()
                grid.scrollToPosition(0)
            },
            LinearLayout.LayoutParams(-2, dp(43)).apply { setMargins(dp(3), 0, dp(3), 0) },
        )
    }

    private fun refreshPhotos() {
        val activeAlbum = album
        val totalInScope = if (activeAlbum == null) library.size else library.count { it.albumKey == activeAlbum.first }
        if (::folderTitleLabel.isInitialized) {
            folderTitleLabel.text = if (activeAlbum != null) "${activeAlbum.second} ($totalInScope)" else "Photos"
            val isExcluded = activeAlbum != null && !panel.albumEnabled(activeAlbum.first)
            folderExcludedBadge.visibility = if (isExcluded) View.VISIBLE else View.GONE
            if (activeAlbum != null) {
                folderBackupButton.text = if (panel.pendingFolderBackupKey() == activeAlbum.first) "Resume folder" else "Back up folder"
            }
        }
        if (::folderProgressBar.isInitialized) {
            val summary = panel.activeProgressSummary()
            folderProgressBar.removeAllViews()
            folderProgressBar.visibility = if (summary != null) View.VISIBLE else View.GONE
            if (summary != null) {
                folderProgressBar.addView(label(summary, 12, secondary = true), LinearLayout.LayoutParams(0, -2, 1f))
                folderProgressBar.addView(action("Cancel") { panel.cancelBackup() })
            }
        }
        visible = if (album == null && filter == Filter.ALL) library else library.filter { media ->
            if (album?.first?.let { it != media.albumKey } == true) return@filter false
            when (filter) {
                Filter.ALL -> true
                Filter.PHOTOS -> !media.isVideo
                Filter.VIDEOS -> media.isVideo
                Filter.BACKED -> panel.status(media) in setOf("backed_up", "backed_up_offline")
                Filter.UNBACKED -> panel.status(media) in setOf("not_backed_up", "modified", "missing_on_destination")
                Filter.PENDING -> panel.status(media) !in setOf("backed_up", "backed_up_offline")
                Filter.FAILED -> panel.status(media) == "failed"
            }
        }
        val space = grid.width.takeIf { it > 0 } ?: resources.displayMetrics.widthPixels
        gridAdapter.show(visible, ((space - dp(4)) / columns - dp(2)).coerceAtLeast(dp(32)))
        empty.visibility = if (visible.isEmpty()) View.VISIBLE else View.GONE
        empty.text = when {
            !hasLibraryAccess() -> "Grant access to see photos and videos on this phone."
            scanning -> "Loading photos and videos…"
            readFailed -> "Media could not be read. Check Android permissions."
            library.isEmpty() -> "No accessible photos or videos."
            else -> "No media match this view."
        }
        refreshSelection()
    }

    private fun toggleSelection(item: LocalMedia) {
        selectionState.toggle(item.key)
        refreshSelection()
        gridAdapter.refreshBadges()
    }

    private fun refreshSelection() {
        updateBackGesture()
        if (::folderSelectButton.isInitialized) {
            folderSelectButton.text = if (selectionState.isActive) "Done" else "Select"
        }
        selectionBar.removeAllViews()
        selectionBar.visibility = if (selectionState.isActive) View.VISIBLE else View.GONE
        if (!selectionState.isActive) return

        val selectedItems = library.filter { selectionState.isSelected(it.key) }
        val topRow = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            addView(
                label(selectionState.countLabel(visible.size, inFolder = album != null), 14, bold = true),
                LinearLayout.LayoutParams(0, -2, 1f),
            )
            addView(action("Select All") {
                selectionState.selectAll(visible.map { it.key })
                refreshSelection()
                gridAdapter.refreshBadges()
            }.apply {
                isEnabled = visible.isNotEmpty()
                if (!isEnabled) alpha = 0.45f
                setPadding(dp(8), 0, dp(8), 0)
            })
            addView(action("Deselect All") {
                selectionState.deselectAll()
                refreshSelection()
                gridAdapter.refreshBadges()
            }.apply {
                isEnabled = selectionState.hasSelection
                if (!isEnabled) alpha = 0.45f
                setPadding(dp(8), 0, dp(8), 0)
            })
        }
        val hasBackedUpSelected = selectedItems.any { panel.canDeleteBackup(it) }
        val actionRow = LinearLayout(this).apply {
            gravity = Gravity.CENTER_VERTICAL
            setPadding(0, dp(4), 0, 0)
            addView(action("Back Up", true) {
                panel.backupSelected(selectedItems) { clearSelection() }
            }.apply {
                isEnabled = selectionState.hasSelection && panel.canBackup()
                if (!isEnabled) alpha = 0.45f
                setPadding(dp(8), 0, dp(8), 0)
            })
            addView(action("Delete Backup") {
                panel.requestDeleteBackups(selectedItems) { clearSelection() }
            }.apply {
                isEnabled = hasBackedUpSelected
                if (!isEnabled) alpha = 0.45f
                setPadding(dp(8), 0, dp(8), 0)
            })
            addView(action("Share") {
                share(selectedItems)
                clearSelection()
            }.apply {
                isEnabled = selectionState.hasSelection
                if (!isEnabled) alpha = 0.45f
                setPadding(dp(8), 0, dp(8), 0)
            })
            addView(action("Done") { clearSelection() }.apply {
                setPadding(dp(8), 0, dp(8), 0)
            })
        }
        selectionBar.addView(topRow)
        selectionBar.addView(actionRow)
    }

    private fun clearSelection() {
        selectionState.exitSelectionMode()
        refreshSelection()
        gridAdapter.refreshBadges()
    }

    private fun chooseDensity() {
        val options = arrayOf("2 columns", "3 columns", "4 columns", "5 columns", "6 columns")
        AlertDialog.Builder(this).setTitle("Grid density")
            .setSingleChoiceItems(options, columns - 2) { dialog, index ->
                changeDensity(index + 2)
                dialog.dismiss()
            }.setNegativeButton("Cancel", null).show()
    }

    private fun changeDensity(value: Int) {
        columns = value.coerceIn(2, 6)
        preferences.edit().putInt("columns", columns).apply()
        if (tab == Tab.PHOTOS) {
            gridLayout.spanCount = columns
            refreshPhotos()
        }
    }

    private fun enableGridPinch() {
        val detector = ScaleGestureDetector(this, object : ScaleGestureDetector.SimpleOnScaleGestureListener() {
            private var scale = 1f
            override fun onScaleBegin(detector: ScaleGestureDetector): Boolean { scale = 1f; return true }
            override fun onScale(detector: ScaleGestureDetector): Boolean { scale *= detector.scaleFactor; return true }
            override fun onScaleEnd(detector: ScaleGestureDetector) {
                when {
                    scale < 0.80f && columns < 6 -> changeDensity(columns + 1)
                    scale > 1.25f && columns > 2 -> changeDensity(columns - 1)
                }
            }
        }).apply { isQuickScaleEnabled = false }
        grid.addOnItemTouchListener(object : RecyclerView.SimpleOnItemTouchListener() {
            override fun onInterceptTouchEvent(view: RecyclerView, event: MotionEvent): Boolean {
                detector.onTouchEvent(event)
                return event.pointerCount > 1
            }
            override fun onTouchEvent(view: RecyclerView, event: MotionEvent) { detector.onTouchEvent(event) }
        })
    }

    private fun buildAlbums() {
        val page = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        page.addView(label("Albums", 20, bold = true).apply {
            setPadding(dp(14), dp(8), dp(14), dp(8))
            isAccessibilityHeading = true
        })
        val list = RecyclerView(this).apply { layoutManager = LinearLayoutManager(this@MainActivity) }
        val adapter = AlbumAdapter()
        albumAdapter = adapter
        list.adapter = adapter
        list.itemAnimator = null
        page.addView(list, LinearLayout.LayoutParams(-1, 0, 1f))
        body.addView(page, FrameLayout.LayoutParams(-1, -1))
        refreshAlbums()
    }

    private fun refreshAlbums() {
        val groups = library.groupBy { it.albumKey }.values
        albumAdapter?.show(groups.sortedWith(compareBy(String.CASE_INSENSITIVE_ORDER) { it.first().album }))
    }

    private inner class AlbumAdapter : RecyclerView.Adapter<AlbumHolder>() {
        private var albums: List<List<LocalMedia>> = emptyList()

        fun show(groups: List<List<LocalMedia>>) { albums = groups; notifyDataSetChanged() }
        override fun getItemCount(): Int = albums.size
        override fun onCreateViewHolder(parent: ViewGroup, viewType: Int) = AlbumHolder()
        override fun onBindViewHolder(holder: AlbumHolder, position: Int) { holder.bind(albums[position]) }
        override fun onViewRecycled(holder: AlbumHolder) { thumbnails.clear(holder.thumbnail) }
    }

    private inner class AlbumHolder : RecyclerView.ViewHolder(LinearLayout(this@MainActivity)) {
        private val row = itemView as LinearLayout
        val thumbnail = ImageView(this@MainActivity).apply {
            scaleType = ImageView.ScaleType.CENTER_CROP
            background = rounded(colors.inset, dp(8))
            clipToOutline = true
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        }
        private val name = label("", 16, bold = true)
        private val counts = label("", 13, secondary = true)
        private val auto = Switch(this@MainActivity).apply {
            text = "Included"
            setTextColor(colors.secondary)
        }

        init {
            row.orientation = LinearLayout.HORIZONTAL
            row.gravity = Gravity.CENTER_VERTICAL
            row.setPadding(dp(12), dp(8), dp(12), dp(8))
            row.layoutParams = RecyclerView.LayoutParams(-1, -2)
            row.addView(thumbnail, LinearLayout.LayoutParams(dp(66), dp(66)))
            row.addView(LinearLayout(this@MainActivity).apply {
                orientation = LinearLayout.VERTICAL
                setPadding(dp(12), 0, dp(8), 0)
                addView(name)
                addView(counts)
            }, LinearLayout.LayoutParams(0, -2, 1f))
            row.addView(auto)
        }

        fun bind(items: List<LocalMedia>) {
            val item = items.first()
            val included = panel.albumEnabled(item.albumKey)
            name.text = if (included) item.album else "${item.album} (Excluded)"
            row.alpha = if (included) 1f else 0.72f
            val backed = items.count { panel.status(it) in setOf("backed_up", "backed_up_offline") }
            val stateNote = if (included) "Included in backup" else "Excluded from backup"
            counts.text = "${items.size} items · $backed backed up · ${items.size - backed} pending\n$stateNote"
            auto.setOnCheckedChangeListener(null)
            auto.isChecked = included
            auto.text = if (included) "Included" else "Excluded"
            auto.contentDescription = "Include ${item.album} in backup"
            auto.setOnCheckedChangeListener { _, active ->
                panel.setAlbumEnabled(item.albumKey, active)
                auto.text = if (active) "Included" else "Excluded"
                name.text = if (active) item.album else "${item.album} (Excluded)"
                row.alpha = if (active) 1f else 0.72f
                counts.text = "${items.size} items · $backed backed up · ${items.size - backed} pending\n" +
                    if (active) "Included in backup" else "Excluded from backup"
            }
            row.setOnClickListener {
                album = item.albumKey to item.album
                selectionState.onFolderChanged(item.albumKey)
                filter = Filter.ALL
                showTab(Tab.PHOTOS)
            }
            thumbnails.load(thumbnail, item, dp(100))
        }
    }

    private fun buildSettings() {
        val page = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(12), 0, dp(12), dp(12))
        }
        val heading = label("Settings", 20, bold = true).apply {
            setPadding(dp(2), dp(8), dp(2), dp(5))
            isAccessibilityHeading = true
        }
        page.addView(heading)
        page.addView(action("Gallery grid density") { chooseDensity() })
        page.addView(action(getString(R.string.map_offline)) { mapPanel.packages.show() })
        page.addView(action(getString(R.string.map_privacy)) { mapPanel.privacy() })
        page.addView(action("Manage media permissions") {
            if (hasFullLibraryAccess()) openPermissionSettings() else requestLibraryAccess()
        })
        if (!granted(Manifest.permission.ACCESS_MEDIA_LOCATION)) {
            page.addView(action("Allow original media metadata") {
                val permission = Manifest.permission.ACCESS_MEDIA_LOCATION
                if (preferences.getBoolean("asked_original", false) &&
                    !shouldShowRequestPermissionRationale(permission)) {
                    openPermissionSettings()
                } else {
                    preferences.edit().putBoolean("asked_original", true).apply()
                    requestPermissions(arrayOf(permission), REQUEST_ORIGINAL)
                }
            })
        }
        page.addView(panel.settings(), LinearLayout.LayoutParams(-1, -2))
        body.addView(ScrollView(this).apply { addView(page) }, FrameLayout.LayoutParams(-1, -1))
    }

    private fun showViewer(item: LocalMedia, items: List<LocalMedia> = visible) {
        val index = items.indexOfFirst { it.key == item.key }
        if (index < 0) return
        val opened = MediaViewer(
            activity = this,
            media = items,
            startAt = index,
            status = panel::status,
            details = panel::backupDetails,
            canBackup = panel::canBackup,
            canDeleteBackup = panel::canDeleteBackup,
            backup = { panel.backup(listOf(it.key)) },
            deleteBackup = { panel.requestDeleteBackups(listOf(it)) },
            share = { share(listOf(it)) },
            deleteLocal = ::deleteLocal,
            exit = ::closeViewer,
        )
        viewer = opened
        main.visibility = View.GONE
        shell.addView(opened.view, FrameLayout.LayoutParams(-1, -1))
        lightSystemBars(false)
        updateBackGesture()
    }

    private fun closeViewer() {
        val opened = viewer ?: return
        opened.close()
        shell.removeView(opened.view)
        viewer = null
        main.visibility = View.VISIBLE
        lightSystemBars(!colors.dark)
        updateBackGesture()
    }

    private fun lightSystemBars(light: Boolean) {
        if (Build.VERSION.SDK_INT >= 30) {
            val mask = WindowInsetsController.APPEARANCE_LIGHT_STATUS_BARS or
                WindowInsetsController.APPEARANCE_LIGHT_NAVIGATION_BARS
            window.insetsController?.setSystemBarsAppearance(if (light) mask else 0, mask)
        } else {
            val mask = View.SYSTEM_UI_FLAG_LIGHT_STATUS_BAR or View.SYSTEM_UI_FLAG_LIGHT_NAVIGATION_BAR
            val current = window.decorView.systemUiVisibility
            window.decorView.systemUiVisibility = if (light) current or mask else current and mask.inv()
        }
    }

    private fun share(items: List<LocalMedia>) {
        if (items.isEmpty()) return
        val type = when {
            items.all { it.isVideo } -> "video/*"
            items.none { it.isVideo } -> "image/*"
            else -> "*/*"
        }
        try {
            val uris = ArrayList(items.map { it.uri })
            val clip = ClipData.newUri(contentResolver, "PocketDrive media", uris.first())
            uris.drop(1).forEach { clip.addItem(ClipData.Item(it)) }
            val intent = Intent(if (uris.size == 1) Intent.ACTION_SEND else Intent.ACTION_SEND_MULTIPLE).apply {
                setType(type)
                if (uris.size == 1) putExtra(Intent.EXTRA_STREAM, uris.first())
                else putParcelableArrayListExtra(Intent.EXTRA_STREAM, uris)
                clipData = clip
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            startActivity(Intent.createChooser(intent, "Share media"))
        } catch (_: RuntimeException) {
            Toast.makeText(this, "Android could not share these files. Check media access or try a smaller selection.",
                Toast.LENGTH_LONG).show()
        }
    }

    private fun deleteLocal(item: LocalMedia) {
        AlertDialog.Builder(this).setTitle("Delete local copy?")
            .setMessage("Remove ${item.name} from this phone. Any Windows backup will remain on its destination.")
            .setNegativeButton("Cancel", null).setPositiveButton("Delete") { _, _ ->
                try {
                    if (Build.VERSION.SDK_INT >= 30) {
                        val request = MediaStore.createDeleteRequest(contentResolver, listOf(item.uri))
                        startIntentSenderForResult(request.intentSender, REQUEST_DELETE, null, 0, 0, 0)
                    } else {
                        deleteOnce(item.uri)
                    }
                } catch (_: Exception) {
                    Toast.makeText(this, "Android could not remove this media.", Toast.LENGTH_SHORT).show()
                }
            }.show()
    }

    private fun deleteOnce(uri: Uri) {
        try {
            if (contentResolver.delete(uri, null, null) > 0) { closeViewer(); scan() }
        } catch (consent: RecoverableSecurityException) {
            pendingDelete = uri
            startIntentSenderForResult(consent.userAction.actionIntent.intentSender,
                REQUEST_LEGACY_DELETE, null, 0, 0, 0)
        }
    }

    private fun granted(permission: String): Boolean = checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED

    private fun hasFullLibraryAccess(): Boolean = if (Build.VERSION.SDK_INT >= 33) {
        granted(Manifest.permission.READ_MEDIA_IMAGES) && granted(Manifest.permission.READ_MEDIA_VIDEO)
    } else granted(Manifest.permission.READ_EXTERNAL_STORAGE)

    private fun hasSelectedMediaAccess(): Boolean =
        Build.VERSION.SDK_INT >= 34 && granted(Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED)

    private fun hasLibraryAccess(): Boolean = when {
        hasSelectedMediaAccess() -> true
        Build.VERSION.SDK_INT >= 33 -> granted(Manifest.permission.READ_MEDIA_IMAGES) || granted(Manifest.permission.READ_MEDIA_VIDEO)
        else -> hasFullLibraryAccess()
    }

    private fun requestLibraryAccess() {
        if (hasFullLibraryAccess()) {
            Toast.makeText(this, "All photos and videos are accessible.", Toast.LENGTH_SHORT).show()
            return
        }
        val permissions = when {
            Build.VERSION.SDK_INT >= 34 -> arrayOf(Manifest.permission.READ_MEDIA_IMAGES,
                Manifest.permission.READ_MEDIA_VIDEO, Manifest.permission.READ_MEDIA_VISUAL_USER_SELECTED)
            Build.VERSION.SDK_INT >= 33 -> arrayOf(Manifest.permission.READ_MEDIA_IMAGES, Manifest.permission.READ_MEDIA_VIDEO)
            else -> arrayOf(Manifest.permission.READ_EXTERNAL_STORAGE)
        }
        if (!hasSelectedMediaAccess() && preferences.getBoolean("asked_media", false) &&
            permissions.filterNot(::granted).none(::shouldShowRequestPermissionRationale)) {
            openPermissionSettings()
            return
        }
        preferences.edit().putBoolean("asked_media", true).apply()
        requestPermissions(permissions, REQUEST_LIBRARY)
    }

    private fun openPermissionSettings() {
        startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$packageName")))
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, results: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, results)
        when (requestCode) {
            REQUEST_LIBRARY -> scan()
            REQUEST_ORIGINAL -> if (tab == Tab.SETTINGS) showTab(Tab.SETTINGS)
            else -> panel.onPermissionResult(requestCode, results)
        }
    }

    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (mapPanel.packages.result(requestCode, resultCode, data)) return
        when (requestCode) {
            REQUEST_DELETE -> if (resultCode == RESULT_OK) { closeViewer(); scan() }
            REQUEST_LEGACY_DELETE -> {
                val uri = pendingDelete
                pendingDelete = null
                if (resultCode == RESULT_OK && uri != null) {
                    runCatching { contentResolver.delete(uri, null, null) }
                    closeViewer()
                    scan()
                }
            }
            else -> panel.onActivityResult(requestCode, resultCode, data)
        }
    }

    private fun hasGalleryBack(): Boolean =
        viewer != null || selectionState.isActive || album != null || tab != Tab.PHOTOS

    private fun updateBackGesture() {
        if (Build.VERSION.SDK_INT < 33) return
        if (hasGalleryBack()) {
            if (unregisterBackGesture == null) {
                val dispatcher = onBackInvokedDispatcher
                val callback = OnBackInvokedCallback { galleryBack() }
                dispatcher.registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_DEFAULT, callback)
                unregisterBackGesture = { dispatcher.unregisterOnBackInvokedCallback(callback) }
            }
        } else {
            unregisterBackGesture?.invoke()
            unregisterBackGesture = null
        }
    }

    private fun galleryBack() {
        when {
            viewer != null -> closeViewer()
            tab == Tab.PHOTOS && selectionState.isActive -> clearSelection()
            tab == Tab.PHOTOS && album != null -> {
                album = null
                selectionState.onFolderChanged(null)
                showTab(Tab.ALBUMS)
            }
            tab != Tab.PHOTOS -> {
                album = null
                selectionState.onFolderChanged(null)
                showTab(Tab.PHOTOS)
            }
        }
    }

    // Android 13+ delegates custom back handling through OnBackInvokedDispatcher.
    @SuppressLint("GestureBackNavigation")
    override fun onBackPressed() {
        if (hasGalleryBack()) galleryBack() else super.onBackPressed()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putBoolean("map", tab == Tab.MAP)
        if (tab == Tab.MAP) mapPanel.saveState(outState)
        super.onSaveInstanceState(outState)
    }

    override fun onDestroy() {
        mapPanel.close()
        destroyed = true
        unregisterBackGesture?.invoke()
        contentResolver.unregisterContentObserver(mediaObserver)
        handler.removeCallbacksAndMessages(null)
        querySignal?.cancel()
        queryTask?.cancel(true)
        queryWorker.shutdownNow()
        viewer?.close()
        panel.close()
        thumbnails.close()
        super.onDestroy()
    }

    private fun label(text: String, size: Int, bold: Boolean = false, secondary: Boolean = false) =
        TextView(this).apply {
            this.text = text
            textSize = size.toFloat()
            setTextColor(if (secondary) colors.secondary else colors.text)
            if (bold) typeface = Typeface.DEFAULT_BOLD
        }

    private fun action(title: String, active: Boolean = false, click: () -> Unit) = label(title, 13, bold = active).apply {
        gravity = Gravity.CENTER
        minHeight = dp(44)
        setPadding(dp(10), 0, dp(10), 0)
        setTextColor(if (active) colors.accent else colors.text)
        background = rounded(if (active) colors.selected else colors.inset, dp(12))
        isFocusable = true
        setOnClickListener { click() }
    }

    private companion object {
        const val REQUEST_LIBRARY = 1200
        const val REQUEST_ORIGINAL = 1201
        const val REQUEST_DELETE = 1202
        const val REQUEST_LEGACY_DELETE = 1203
    }
}
