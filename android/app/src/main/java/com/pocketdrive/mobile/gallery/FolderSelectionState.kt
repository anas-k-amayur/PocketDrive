package com.pocketdrive.mobile.gallery

class FolderSelectionState {
    var activeFolderKey: String? = null
        private set
    var selectionMode: Boolean = false
        private set
    private val selected = linkedSetOf<String>()

    val selectedKeys: Set<String> get() = selected.toSet()
    val count: Int get() = selected.size
    val hasSelection: Boolean get() = selected.isNotEmpty()
    val isActive: Boolean get() = selectionMode || selected.isNotEmpty()

    fun isSelected(key: String): Boolean = key in selected

    fun enterSelectionMode() {
        selectionMode = true
    }

    fun exitSelectionMode() {
        selectionMode = false
        selected.clear()
    }

    fun toggle(key: String) {
        selectionMode = true
        if (!selected.add(key)) selected.remove(key)
    }

    fun selectAll(visibleKeys: Collection<String>) {
        selectionMode = true
        selected.addAll(visibleKeys)
    }

    fun deselectAll() {
        selected.clear()
    }

    fun retainExisting(validKeys: Set<String>) {
        selected.retainAll(validKeys)
    }

    fun onFolderChanged(newFolderKey: String?) {
        if (activeFolderKey != newFolderKey) {
            activeFolderKey = newFolderKey
            selectionMode = false
            selected.clear()
        }
    }

    fun resetForTabChange() {
        selectionMode = false
        selected.clear()
    }

    fun countLabel(visibleCount: Int, inFolder: Boolean): String = when {
        inFolder && visibleCount > 0 -> "${selected.size} of $visibleCount selected"
        else -> "${selected.size} selected"
    }
}
