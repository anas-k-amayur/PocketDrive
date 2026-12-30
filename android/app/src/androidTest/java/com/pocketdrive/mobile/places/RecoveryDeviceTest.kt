package com.pocketdrive.mobile.places

import android.content.Context
import android.content.ContextWrapper
import android.net.Uri
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.pocketdrive.mobile.backup.*
import com.pocketdrive.mobile.gallery.LocalMedia
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.IOException
import java.security.MessageDigest
import java.util.UUID

/** A fresh in-memory database and isolated preferences. No MediaStore or network access. */
@RunWith(AndroidJUnit4::class)
class RecoveryDeviceTest {
    private val drive = Destination("synthetic", "drive")
    private val folder = AuthorizedFolder(drive.server, "folder", "profile", "Sample", "Camera")
    private val item = LocalMedia("local", Uri.EMPTY, "sample", 1, 1, "sample.jpg", "DCIM/",
        "Camera", "image/jpeg", 4, 2000, 1000, 1, 1, 0)
    private fun digest(data: String) = MessageDigest.getInstance("SHA-256")
        .digest(data.toByteArray()).joinToString("") { "%02x".format(it) }
    private val entry = RemoteMedia("replica", item.key, item.name, item.relativePath, item.album,
        item.mime, item.capturedAt, item.modifiedAt, item.size, digest("abcd"), 1, 2, "verified",
        drive.id, "asset", folder.folderId)

    private fun isolated(test: (BackupStore,BackupEngine) -> Unit) {
        val base = InstrumentationRegistry.getInstrumentation().targetContext
        val prefix = "recovery-" + UUID.randomUUID()
        val app = object : ContextWrapper(base) {
            override fun getApplicationContext(): Context = this
            override fun getSharedPreferences(name: String, mode: Int) =
                base.getSharedPreferences(prefix + name, mode)
        }
        try {
            BackupStore(app, databaseName = null).use { store ->
                store.upsertSingleLocation(StorageLocation(drive.server, drive.id, "Test", available = true))
                test(store, BackupEngine(app, store))
            }
        } finally {
            base.deleteSharedPreferences(prefix + "places")
            base.deleteSharedPreferences(prefix + "media_backup")
        }
    }

    @Test fun assignmentResetIsAtomicAndScoped() = isolated { store, engine ->
        val other = Destination("other",drive.id)
        engine.queue(drive, listOf(item))
        store.upsertFolders(drive.server, listOf(folder))
        assertTrue(store.hasPendingTransfers(drive)) // First assignment preserves local queue.
        engine.queue(other, listOf(item))
        store.merge(drive, listOf(entry), 900)
        val oldScope = store.scope(drive.server)
        val second = drive.copy(id = "second")
        store.merge(second, listOf(entry.copy(locationId=second.id, id="replica-two")), 950)
        engine.reconcileRecords(drive,listOf(item),true,oldScope) { entry.hash }
        engine.queue(second, listOf(item))
        val db = store.writableDatabase
        db.execSQL("INSERT INTO place_media(id,local_key) VALUES(10,'local')")
        db.execSQL("INSERT INTO place_manual(id,action,lat,lon,base,version) VALUES(10,'manual',0,0,0,1)")
        store.upsertFolders(drive.server,listOf(folder.copy(displayName="Renamed")))
        assertEquals(900L,store.revision(drive))
        assertEquals(950L,store.revision(second))
        assertTrue(store.hasPendingTransfers(second))
        assertEquals(2,store.allReplicas(drive.server).size)
        val next = folder.copy(folderId="another")
        db.execSQL("""CREATE TRIGGER reject_test BEFORE INSERT ON authorized_folders
            BEGIN SELECT RAISE(ABORT,'test'); END""")
        assertTrue(runCatching { store.upsertFolders(drive.server,listOf(next)) }.isFailure)
        db.execSQL("DROP TRIGGER reject_test")
        assertEquals(oldScope,store.scope(drive.server))
        assertEquals(900L,store.revision(drive))
        assertTrue(store.hasPendingTransfers(second))
        store.upsertFolders(drive.server,listOf(next))
        assertEquals(0L,store.revision(drive))
        assertEquals(0L,store.revision(second))
        assertTrue(store.records(drive).isEmpty())
        assertTrue(store.pendingRecords(second).isEmpty())
        assertTrue(store.allReplicas(drive.server).isEmpty())
        assertTrue(store.allLibraryManifest(drive.server).isEmpty())
        assertTrue(store.hasPendingTransfers(other))
        db.rawQuery("SELECT 1 FROM place_manual WHERE id=10",null).use { assertTrue(it.moveToFirst()) }
        assertTrue(runCatching { store.merge(drive,emptyList(),951,oldScope) }.exceptionOrNull() is IOException)
        val current = entry.copy(folderId=next.folderId)
        assertTrue(runCatching { store.merge(drive,listOf(current,entry),1) }.exceptionOrNull() is IOException)
        assertEquals(0L,store.revision(drive))
        assertTrue(store.manifest(drive).isEmpty())
        store.merge(drive,listOf(current),1)
        assertEquals(1L,store.revision(drive))
        store.upsertFolders(drive.server,listOf(next.copy(profileId="changed")))
        assertEquals(0L,store.revision(drive))
        assertTrue(store.allReplicas(drive.server).isEmpty())
    }

    @Test fun verifiedManifestSkipsQueueButChangedBytesUpload() = isolated { store, engine ->
        store.upsertFolders(drive.server,listOf(folder))
        store.merge(drive,listOf(entry),42)
        val scope = store.scope(drive.server)
        engine.reconcileRecords(drive,listOf(item),true,scope) { digest("abcd") }
        engine.queue(drive,listOf(item))
        assertEquals(BackupStatus.BACKED_UP,store.records(drive)[item.key]?.status)
        assertFalse(store.hasPendingTransfers(drive))
        store.upsertSingleLocation(StorageLocation(drive.server,drive.id,"Test",available=false))
        engine.reconcileRecords(drive,listOf(item),false,scope) { fail("Unchanged item hashed"); null }
        assertEquals(BackupStatus.BACKED_UP_OFFLINE,store.records(drive)[item.key]?.status)
        assertEquals(42L,store.revision(drive))
        engine.queue(drive,listOf(item),automatic=true)
        assertFalse(store.hasPendingTransfers(drive))
        store.upsertSingleLocation(StorageLocation(drive.server,drive.id,"Test",available=true))
        val reimport = item.copy(generation=2)
        engine.reconcileRecords(drive,listOf(reimport),true,scope) { digest("abcd") }
        engine.queue(drive,listOf(reimport))
        assertFalse(store.hasPendingTransfers(drive))
        val modified = item.copy(generation=3)
        engine.reconcileRecords(drive,listOf(modified),true,scope) { digest("abce") }
        assertEquals(BackupStatus.MODIFIED,store.records(drive)[item.key]?.status)
        engine.queue(drive,listOf(modified))
        assertTrue(store.hasPendingTransfers(drive))
    }

    @Test fun freshInstallSkipsVerifiedPagesAndKeepsDistinctKeys() = isolated { store, engine ->
        store.upsertFolders(drive.server,listOf(folder))
        val scope = store.scope(drive.server)
        val originals = List(64) { i -> item.copy(key="synthetic:$i",id=i.toLong()) }
        // Two distinct logical photos share identical bytes. Each original
        // source key should retain its own verified replica after recovery.
        val entries = originals.mapIndexed { i,photo ->
            entry.copy(id="copy-$i",assetId="asset-$i",key=photo.key,hash=digest("%04d".format(java.util.Locale.ROOT,i/2)))
        }
        entries.chunked(30).forEach { page ->
            store.merge(drive,page,store.revision(drive)+page.size,scope)
        }
        assertEquals(64L,store.revision(drive))
        engine.reconcileRecords(drive,originals,true,scope) { null }
        assertTrue(store.records(drive).isEmpty())
        engine.reconcileRecords(drive,originals,true,scope) { entries[it.id.toInt()].hash }
        val recovered = store.records(drive)
        for (e in entries) assertEquals(e.id,recovered.getValue(e.key).remoteId)
        val fresh = item.copy(key="new",id=1000L)
        engine.queue(drive,originals + fresh,automatic=true)
        assertEquals(listOf(fresh.key),store.pendingRecords(drive).map { it.key })
        store.upsertSingleLocation(StorageLocation(drive.server,drive.id,"Test",available=false))
        engine.reconcileRecords(drive,originals,false,scope) { fail("Cached originals rehashed"); null }
        val offline = store.records(drive)
        for (e in entries) {
            assertEquals(e.id,offline.getValue(e.key).remoteId)
            assertEquals(BackupStatus.BACKED_UP_OFFLINE,offline.getValue(e.key).status)
        }
    }

    @Test fun noVerificationOrWrongFolderCannotCount() = isolated { store, engine ->
        store.upsertFolders(drive.server,listOf(folder))
        store.merge(drive,listOf(entry.copy(verified=0)),1)
        assertTrue(store.allVerifiedManifest(drive.server).isEmpty())
        val scope = store.scope(drive.server)
        engine.reconcileRecords(drive,listOf(item),true,scope) { entry.hash }
        engine.queue(drive,listOf(item))
        assertTrue(store.hasPendingTransfers(drive))
        store.merge(drive,listOf(entry),2)
        val db = store.writableDatabase
        db.execSQL("UPDATE remote_replicas SET folder_id='old'")
        db.execSQL("UPDATE manifest SET folder_id='old'")
        engine.reconcileRecords(drive,listOf(item),true,scope) { entry.hash }
        assertTrue(store.hasPendingTransfers(drive))
        store.upsertFolders(drive.server,listOf(folder))
        assertEquals(0L,store.revision(drive))
        assertTrue(store.records(drive).isEmpty())
        assertTrue(store.allReplicas(drive.server).isEmpty())
        store.saveManifestEntry(drive.server,entry.copy(folderId=""))
        assertEquals(folder.folderId, store.allVerifiedManifest(drive.server).single().folderId)
        store.upsertFolders(drive.server,emptyList())
        assertTrue(store.allVerifiedManifest(drive.server).isEmpty())
    }
}
