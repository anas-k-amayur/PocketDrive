package com.pocketdrive.mobile.backup

import android.content.Context
import org.json.JSONObject

class BackupPreferences(context: Context) {
    private val preferences = context.getSharedPreferences("media_backup", Context.MODE_PRIVATE)

    var automatic: Boolean
        get() = preferences.getBoolean("automatic", false)
        set(value) { preferences.edit().putBoolean("automatic", value).apply() }
    var charging: Boolean
        get() = preferences.getBoolean("charging", false)
        set(value) { preferences.edit().putBoolean("charging", value).apply() }
    var paused: Boolean
        get() = preferences.getBoolean("paused", false)
        set(value) { preferences.edit().putBoolean("paused", value).apply() }

    fun albumEnabled(album: String) = preferences.getBoolean("album.$album", true)

    fun setAlbumEnabled(album: String, enabled: Boolean) {
        preferences.edit().putBoolean("album.$album", enabled).apply()
    }

    fun excludedAlbums(knownAlbumKeys: Collection<String>): Set<String> =
        knownAlbumKeys.filterTo(linkedSetOf()) { !albumEnabled(it) }

    var pendingFolderBackup: String?
        get() = preferences.getString("pending_folder_backup", null)?.takeIf { it.isNotBlank() }
        set(value) {
            if (value.isNullOrBlank()) preferences.edit().remove("pending_folder_backup").apply()
            else preferences.edit().putString("pending_folder_backup", value).apply()
        }

    var pendingScopeKeys: Set<String>?
        get() = preferences.getStringSet("pending_scope_keys", null)?.toSet()?.takeIf { it.isNotEmpty() }
        set(value) {
            if (value.isNullOrEmpty()) preferences.edit().remove("pending_scope_keys").apply()
            else preferences.edit().putStringSet("pending_scope_keys", HashSet(value)).apply()
        }

    var pendingScopeLabel: String?
        get() = preferences.getString("pending_scope_label", null)?.takeIf { it.isNotBlank() }
        set(value) {
            if (value.isNullOrBlank()) preferences.edit().remove("pending_scope_label").apply()
            else preferences.edit().putString("pending_scope_label", value).apply()
        }

    fun clearPendingScope() {
        preferences.edit()
            .remove("pending_folder_backup")
            .remove("pending_scope_keys")
            .remove("pending_scope_label")
            .apply()
    }

    fun cachedDestination(): Destination? =
        storage?.optString("id")?.takeIf { it.isNotBlank() && server.isNotBlank() }
            ?.let { Destination(server, it) }

    fun connection(server: String, name: String, storage: JSONObject) {
        preferences.edit().putString("server", server).putString("server_name", name)
            .putString("storage", storage.toString()).putLong("last_connection", System.currentTimeMillis()).apply()
    }

    val server: String get() = preferences.getString("server", "").orEmpty()
    val serverName: String get() = preferences.getString("server_name", "").orEmpty()
    val storage: JSONObject? get() = preferences.getString("storage", null)?.let(::JSONObject)
    val lastConnection: Long get() = preferences.getLong("last_connection", 0)
}
