package com.pocketdrive.mobile.places

import android.content.ContextWrapper
import android.database.sqlite.SQLiteDatabase
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.os.CancellationSignal
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.exifinterface.media.ExifInterface
import com.pocketdrive.mobile.backup.BackupStore
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.ByteArrayOutputStream
import java.io.File
import java.nio.file.Files

/** Uses only the packaged assets and a synthetic private directory. No gallery grants required. */
@RunWith(AndroidJUnit4::class)
class PlacesDeviceTest {
    private val instrumentation get() = InstrumentationRegistry.getInstrumentation()

    @Test fun restoreFiltersOnlyWithinAuthorizationScope() {
        val filter = PlaceFilter(bounds=Bounds(-5.0,170.0,5.0,-170.0),source=MediaSource.BACKUP_ONLY,
            near=SavedPlace(1,"Test",Point(0.0,179.0)),video=false,start=123,day="2026-12",text="abc",district="West",state="Demo",city="A")
        val saved = MapState.save(filter,4)
        assertEquals(filter,MapState.load(saved,4))
        assertEquals(PlaceFilter(),MapState.load(saved,5))
        assertNull(MapState.save(filter.copy(ids=setOf(1)),4))
    }

    @Test fun androidXExifSyntheticJpeg() {
        val jpeg = File.createTempFile("synthetic",".jpg",instrumentation.targetContext.cacheDir)
        try {
            jpeg.outputStream().use { f ->
                assertTrue(Bitmap.createBitmap(16,16,Bitmap.Config.ARGB_8888)
                    .compress(Bitmap.CompressFormat.JPEG,90,f))
            }
            assertEquals("none",Coordinates.exif(ExifInterface(jpeg)::getAttribute).status)
            // Only this synthetic fixture is written, never a MediaStore item.
            ExifInterface(jpeg).apply {
                setLatLong(-12.5,-65.25)
                setAltitude(18.0)
                saveAttributes()
            }
            val original = jpeg.readBytes()
            val exif=ExifInterface(jpeg)
            assertEquals(Point(-12.5,-65.25),Coordinates.exif(exif::getAttribute).point)
            assertEquals(18.0,exif.getAltitude(0.0),.01)
            assertArrayEquals(original,jpeg.readBytes())
        } finally { jpeg.delete() }
    }

    @Test fun v3ToV4MigrationKeepsManifest() {
        // Invoke the helper callbacks on isolated in-memory databases only.
        BackupStore(instrumentation.targetContext).use { helper ->
            SQLiteDatabase.create(null).use { fresh ->
                helper.onConfigure(fresh)
                helper.onCreate(fresh)
                fresh.rawQuery("SELECT * FROM place_media",null).use { assertEquals(0,it.count) }
            }
            SQLiteDatabase.create(null).use { db ->
                db.execSQL("CREATE TABLE manifest(server,folder_id,asset_id,state,media_key,sha256)")
                db.execSQL("INSERT INTO manifest VALUES('s','f','a','verified','item','synthetic')")
                helper.onUpgrade(db,3,4)
                db.execSQL("INSERT INTO place_media(id,lat,lon,city,dataset) VALUES(1,0,0,'Old',3)")
                db.execSQL("INSERT INTO place_manual(id,action,lat,lon,base,version) VALUES(1,'manual',-5,12,0,1)")
                helper.onUpgrade(db,4,5)
                db.rawQuery("SELECT region_state,district,region_city,city,lat FROM place_media",null).use {
                    assertTrue(it.moveToFirst())
                    for (i in 0..3) assertTrue(it.isNull(i))
                    assertEquals(0.0,it.getDouble(4),0.0)
                }
                db.rawQuery("SELECT state FROM manifest",null).use {
                    assertTrue(it.moveToFirst())
                    assertEquals("verified",it.getString(0))
                }
                db.rawQuery("SELECT * FROM place_manual WHERE lat=-5 AND lon=12",null).use { assertEquals(1,it.count) }
            }
        }
    }

    @Test fun packagedOverviewAndRasterAdapters() {
        val app = instrumentation.targetContext
        // Robolectric's nested sandbox path plus a digest exceeds native SQLite's
        // Windows path limit. Use a fresh host temp directory on Windows only.
        val temp = if (File.separatorChar=='\\') Files.createTempDirectory("pd").toFile()
            else Files.createTempDirectory(app.cacheDir.toPath(),"map-test").toFile()
        try {
            val testContext = object: ContextWrapper(app) {
                override fun getFilesDir() = temp
            }
            val countries = World.countries(testContext)
            assertEquals("India",World.countryAt(testContext,13.0,77.0))
            assertNotNull(World.cityAt(testContext,10.017,76.222))
            assertEquals(177,countries.size)
            val regional = AtlasDetail.load(testContext,Bounds(9.0,75.0,11.0,77.0),8.0,CancellationSignal())
            assertTrue(regional.any { !it.cell.shapes[6].isEmpty && it.cell.names.isNotEmpty() })
            val bytes = ByteArrayOutputStream().apply {
                val raster = Bitmap.createBitmap(256,256,Bitmap.Config.ARGB_8888)
                raster.eraseColor(Color.RED)
                assertTrue(raster.compress(Bitmap.CompressFormat.PNG,100,this))
            }.toByteArray()
            val input = File(temp,"source.mbtiles")
            SQLiteDatabase.openOrCreateDatabase(input,null).use { db ->
                db.execSQL("CREATE TABLE metadata(name TEXT PRIMARY KEY,value TEXT)")
                db.execSQL("""INSERT INTO metadata VALUES ('name','Synthetic'),('format','png'),
                    ('bounds','0,0,180,85'),('attribution','Synthetic fixture')""")
                db.execSQL("""CREATE TABLE tiles(zoom_level INTEGER,tile_column INTEGER,tile_row INTEGER,
                    tile_data BLOB,PRIMARY KEY(zoom_level,tile_column,tile_row))""")
                db.execSQL("INSERT INTO tiles VALUES(1,1,1,?)",arrayOf(bytes))
            }
            val store = RasterStore(testContext,app.getSharedPreferences(temp.name,0))
            input.inputStream().use { store.install(it,null,false,null,{},{}) }
            val installed = store.list().single()
            val r = store.describe(installed)
            assertTrue(store.verify(r) {})
            val keys = listOf(AtlasView.Key(1,1,0),AtlasView.Key(1,1,1))
            val (tiles,credit) = store.tiles(keys,CancellationSignal())
            assertEquals("Synthetic fixture",credit)
            assertEquals(keys.first(),tiles.single().key)
            assertEquals(Color.RED,tiles.single().image.getPixel(0,0))
            store.select(BaseMap.NaturalEarth)
            assertTrue(store.tiles(keys,CancellationSignal()).first.isEmpty())
            store.select(BaseMap.Package(r.id))
            assertEquals(Color.RED,store.tiles(keys,CancellationSignal()).first.single().image.getPixel(0,0))
            store.select(BaseMap.Package("0".repeat(64)))
            assertTrue(store.tiles(keys,CancellationSignal()).first.isEmpty())
            assertEquals(BaseMap.NaturalEarth,store.selected)
            store.select(BaseMap.Package(r.id))
            val failed = runCatching {
                byteArrayOf(1,2,3).inputStream().use { store.install(it,null,false,installed,{},{}) }
            }
            assertTrue(failed.isFailure)
            assertTrue(store.verify(r) {})
            instrumentation.runOnMainSync {
                val map = AtlasView(testContext)
                map.layout(0,0,512,512)
                map.overview=countries
                map.fit(Bounds())
                var opened: Bounds? = null
                map.region = { opened=it }
                assertTrue(map.performClick())
                assertEquals(map.bounds(),opened)
                val image = Bitmap.createBitmap(512,512,Bitmap.Config.ARGB_8888)
                map.draw(Canvas(image))
                val colors = mutableSetOf<Int>()
                for (x in 0..511 step 4) for (y in 0..511 step 4) colors.add(image.getPixel(x,y))
                assertTrue(colors.size>1)
                map.detail = regional
                map.fit(Bounds(9.0,75.0,11.0,77.0))
                map.draw(Canvas(image))
                colors.clear()
                for (x in 0..511 step 4) for (y in 0..511 step 4) colors.add(image.getPixel(x,y))
                assertTrue(colors.size > 8)
            }
            assertTrue(runCatching {
                input.inputStream().use { store.install(it,r,false,null,{},{}) }
            }.exceptionOrNull() is DuplicateMap)
            store.remove(installed)
            assertEquals(BaseMap.NaturalEarth,store.selected)
            assertTrue(store.list().isEmpty())
            val sourceBytes = input.readBytes()
            val half = sourceBytes.size / 2
            assertTrue(runCatching {
                sourceBytes.inputStream(0,half).use { store.install(it,r,false,null,{},{}) }
            }.exceptionOrNull() is java.io.EOFException)
            assertEquals(half.toLong(),store.partial(r).length())
            assertTrue(store.list().isEmpty())
            sourceBytes.inputStream(half,sourceBytes.size-half).use { store.install(it,r,true,null,{},{}) }
            assertTrue(store.verify(r) {})
            assertFalse(store.partial(r).exists())
            store.remove(store.list().single())
            sourceBytes[half] = (sourceBytes[half].toInt() xor 1).toByte()
            assertTrue(runCatching {
                sourceBytes.inputStream().use { store.install(it,r,false,null,{},{}) }
            }.exceptionOrNull() is java.io.IOException)
            assertFalse(store.partial(r).exists())
            assertTrue(store.list().isEmpty())
        } finally { app.deleteSharedPreferences(temp.name); temp.deleteRecursively() }
    }

    @Test fun nativePermissionFilteredClusters() {
        SQLiteDatabase.create(null).use { db ->
            BackupStore(instrumentation.targetContext).use { helper -> helper.onCreate(db) }
            db.execSQL("""INSERT INTO place_media(local_key,seen,mime,lat,lon,source,status,captured,utc_offset)
                VALUES('a',1,'image/jpeg',0,179,'exif','indexed',3600000,'-05:00'),
                      ('b',1,'image/jpeg',0,179,'exif','indexed',3600000,'-05:00'),
                      ('c',0,'image/jpeg',0,179,'exif','indexed',3600000,'-05:00')""")
            db.execSQL(PlaceSchema.project)
            db.execSQL("UPDATE place_media SET world_y=0.5")
            val bounds = Bounds(-1.0,175.0,1.0,-175.0)
            val f = PlaceFilter(bounds=bounds,day="1969-12-31")
            fun count(mask: Int, permitted: Boolean): Int {
                val q = PhotoQuery(f,"",false,mask,1,true,false,"test",permitted)
                return db.rawQuery(q.sql+Places.markerQuery(32.0),q.bindings).use {
                    if (it.moveToFirst()) it.getInt(it.getColumnIndexOrThrow("amount")) else 0
                }
            }
            assertEquals(2,count(3,true))
            assertEquals(0,count(2,true))
            assertEquals(0,count(3,false))
        }
    }

    @Test fun platformSQLiteEffectivePositionAndRollback() {
        SQLiteDatabase.create(null).use { db ->
            db.execSQL("CREATE TABLE manifest(server,folder_id,asset_id,state,media_key,sha256)")
            PlaceSchema.statements.forEach { db.execSQL(it) }
            db.execSQL("INSERT INTO place_media(id,lat,lon,source,status) VALUES(1,0,0,'exif','indexed')")
            db.execSQL(PlaceSchema.project)
            fun point() = db.rawQuery("SELECT effective_lat,effective_lon FROM place_media",null).use {
                assertTrue(it.moveToFirst())
                assertFalse(it.isNull(0))
                Point(it.getDouble(0),it.getDouble(1))
            }
            assertEquals(Point(0.0,0.0),point())
            db.beginTransaction()
            try {
                db.execSQL("INSERT INTO place_manual(id,action,lat,lon,base,version) VALUES(1,'manual',-10,50,0,1)")
                db.execSQL(PlaceSchema.project)
                assertEquals(Point(-10.0,50.0),point())
            } finally { db.endTransaction() }
            assertEquals(Point(0.0,0.0),point())
        }
    }
}
