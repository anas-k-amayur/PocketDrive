package com.pocketdrive.mobile.places

import org.junit.Assert.*
import org.junit.Test
import java.sql.Connection
import java.sql.DriverManager
import kotlin.system.measureNanoTime

class PlacesTest {
    @Test fun importedPolygonsAndHoles() {
        val regions = Boundaries.parse(("Synthetic\nstate\tRegion\t0,0 4,0 4,4 0,4 0,0\n"+
            "district\tമല\t0,0 3,0 3,3 0,3 0,0\t1,1 2,1 2,2 1,2 1,1").toByteArray())
        assertEquals("മല, Region",regions.at(.5,.5))
        assertEquals("Region",regions.at(1.5,1.5))
        assertEquals("Region",regions.lookup(.5,.5)?.state)
        assertNotNull(regions.lookup(.5,.5)?.district)
        assertNull(regions.lookup(1.5,1.5)?.district)
        assertNull(regions.at(3.0,5.0))
        assertThrows(IllegalArgumentException::class.java) {
            Boundaries.parse("bad\nstate\tBad\t1,2".toByteArray())
        }
    }
    @Test fun projectionTileRowsAndBoundaries() {
        assertEquals(0,Mercator.tms(0,0))
        assertEquals(6,Mercator.tms(3,1))
        assertEquals(0.0,Mercator.y(90.0),1e-8)
        assertEquals(1.0,Mercator.y(-90.0),1e-8)
        assertEquals(-180.0,Mercator.lon(Mercator.x(180.0)),1e-9)
        for (lat in listOf(-80.0,0.0,50.0,84.0))
            assertEquals(lat,Mercator.lat(Mercator.y(lat)),1e-8)
        val ring = listOf(Point(-2.0,10.0),Point(2.0,10.0),Point(2.0,15.0),Point(-2.0,15.0))
        val region = World.Country("Synthetic",listOf(ring))
        assertTrue(region.contains(0.0,12.0))
        assertFalse(region.contains(12.0,0.0))
    }

    @Test fun syntheticViewportBenchmark() {
        if (System.getenv("POCKETDRIVE_PLACES_BENCHMARK")!="1") return
        fixture {
            runSql("""WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<100000)
                INSERT INTO place_media(local_key,seen,mime,effective_lat,effective_lon,effective_source,status,world_y)
                SELECT 'key'||i,1,'image/jpeg',(i*739)%16000/100.0-80,(i*3307)%36000/100.0-180,
                'exif','indexed',((i*739)%16000)/16000.0 FROM seq""")
            val world = measureNanoTime {
                assertEquals("100000",read().single())
                assertTrue(read(sql=Places.markerQuery(12.0)).isNotEmpty())
            }
            val times = (0..19).map { i ->
                measureNanoTime {
                    val f = PlaceFilter(bounds=Bounds(-5.0+i,70.0,5.0+i,80.0))
                    assertTrue(read(f,Places.markerQuery(360.0)).isNotEmpty())
                } / 1e6
            }.sorted()
            println("JVM sqlite-jdbc 100k world count and clusters ${world/1e6} ms, viewport median ${times[10]}, p95 ${times[18]} ms")
        }
    }
    @Test fun dmsHemisphereAndMalformedCoordinates() {
        val tags = mutableMapOf("GPSLatitude" to "0/1,0/1,0/1","GPSLongitude" to "123/1,30/1,0/1",
            "GPSLatitudeRef" to "N","GPSLongitudeRef" to "W", "DateTimeOriginal" to "2024:02:29 07:00:00",
            "OffsetTimeOriginal" to "+07:00")
        val observation = Coordinates.exif(tags::get)
        assertEquals(Point(0.0,-123.5),observation.point)
        assertEquals(1709164800000L,observation.captured)
        tags["GPSLatitudeRef"]="S"
        tags["GPSLatitude"]="35/1,30/1,0/1"
        tags["GPSLongitudeRef"]="E"
        tags["GPSLongitude"]="0/1,0/1,0/1"
        assertEquals(Point(-35.5,0.0),Coordinates.exif(tags::get).point)
        tags["GPSLatitudeRef"]="N"
        tags["GPSLatitude"]="0/1,0/1,0/1"
        assertEquals(Point(0.0,0.0),Coordinates.exif(tags::get).point)
        tags["GPSLatitudeRef"]="W"
        assertEquals("corrupt",Coordinates.exif(tags::get).status)
        tags["GPSLatitudeRef"]="N"
        for (invalid in listOf("0/0,0/1,0/1","90/1,0/1,1/1","1/1,60/1,0/1","junk","0/1,0/1")) {
            tags["GPSLatitude"]=invalid
            assertEquals("corrupt",Coordinates.exif(tags::get).status)
        }
        tags.remove("GPSLatitude")
        assertEquals("corrupt",Coordinates.exif(tags::get).status)
        tags.clear()
        assertEquals("none",Coordinates.exif(tags::get).status)
        assertEquals("corrupt",Coordinates.video("+91.0000+003.000/").status)
        assertEquals(Point(-12.5,140.0),Coordinates.video("-12.5+140.0+4.5/").point)
        assertThrows(IllegalArgumentException::class.java) { Point(Double.NaN,20.0) }
        assertThrows(IllegalArgumentException::class.java) { Point(0.0,Double.POSITIVE_INFINITY) }
        assertNull(Coordinates.date("2023:02:29 00:00:00","Z"))
    }

    @Test fun tripsAcrossDateline() {
        val a = Point(0.0,179.95)
        val b = Point(0.0,-179.95)
        val rules = TripRules()
        assertEquals(11.1195,TripDetection.distanceKm(a,b),.001)
        assertFalse(TripDetection.split(rules,a,b,0))
        assertTrue(TripDetection.split(rules,a,b,40*3600000L))
        assertTrue(TripDetection.split(rules,a,Point(20.0,0.0),1000))
        assertFalse(TripDetection.keep(rules,2,3600000L))
        assertTrue(TripDetection.keep(rules,3,3600000L))
    }

    private fun Connection.runSql(sql: String) { createStatement().use { it.execute(sql) } }
    private fun fixture(block: Connection.() -> Unit) {
        Class.forName("org.sqlite.JDBC")
        DriverManager.getConnection("jdbc:sqlite::memory:").use { db ->
            db.runSql("""CREATE TABLE manifest(server,destination,id,media_key,file_name,relative_path,
                album,mime,captured,modified,size,sha256,backed_up,verified,state,asset_id,location_name,folder_id)""")
            db.runSql("CREATE TABLE storage_locations(server_id,location_id,last_available,PRIMARY KEY(server_id,location_id))")
            db.runSql("CREATE TABLE authorized_folders(server_id,folder_id,display_name,PRIMARY KEY(server_id,folder_id))")
            db.runSql("INSERT INTO authorized_folders VALUES('srv','folder','camera')")
            db.runSql("INSERT INTO storage_locations VALUES('srv','a',0),('srv','b',1)")
            for (loc in listOf("a","b")) db.runSql("""INSERT INTO manifest VALUES('srv','$loc','$loc','k',
                'a.jpg','Camera','Camera','image/jpeg',0,0,10,'samebytes',10,20,'verified','asset','$loc','folder')""")
            db.autoCommit=false
            PlaceSchema.statements.forEach { db.runSql(it) }
            db.commit()
            db.block()
        }
    }

    private fun Connection.read(
        f: PlaceFilter = PlaceFilter(), sql: String = "SELECT count(*) FROM hits", online: Boolean = true,
        mask: Int = 3, seen: Long = 1, permitted: Boolean = true, server: String = "srv",
        fullAccess: Boolean = permitted,
    ): List<String> {
        val q = PhotoQuery(f,server,online,mask,seen,true,fullAccess && permitted,"Test",permitted)
        return prepareStatement(q.sql+sql).use { stmt ->
            q.bindings.forEachIndexed { i,v -> stmt.setString(i+1,v) }
            stmt.executeQuery().use { r -> buildList { while (r.next()) add(r.getString(1)) } }
        }
    }

    @Test fun migrationManualOverridesPrivacyAndRollback() = fixture {
        runSql("""INSERT INTO place_media(id,local_key,seen,file_name,album,mime,lat,lon,source,status,captured)
            VALUES(1,'k',1,'a','Camera','image/jpeg',-10,170,'exif','indexed',1234),
            (2,'z',1,'b','Camera','image/jpeg',NULL,NULL,NULL,'none',1234)""")
        runSql(PlaceSchema.project)
        commit()
        assertEquals("1",read().single())
        assertEquals("1",read(PlaceFilter(section=Section.WITHOUT_LOCATION)).single())
        assertEquals("0",read(mask=0).single())
        assertEquals("0",read(seen=2).single())
        assertEquals("0",read(permitted=false).single())
        runSql("INSERT INTO place_manual VALUES(1,'manual',12,30,'α',1,0,1)")
        runSql("UPDATE place_media SET lat=8,lon=90 WHERE id=1")
        runSql(PlaceSchema.project)
        assertEquals("1",read(PlaceFilter(gps="manual",name="α",bounds=Bounds(11.0,29.0,13.0,31.0))).single())
        assertEquals("0",read(PlaceFilter(gps="exif")).single())
        runSql("UPDATE place_media SET conflict=1,remote_action='hidden' WHERE id=1")
        runSql(PlaceSchema.project)
        assertEquals("0",read().single())
        assertEquals("1",read(PlaceFilter(section=Section.CONFLICTS)).single())
        rollback()
        assertEquals("1",read(PlaceFilter(gps="exif")).single())
        runSql("INSERT INTO place_excluded VALUES('Camera')")
        assertEquals("0",read().single())
    }

    @Test fun firstLinkDoesNotResurrectHiddenLocation() = fixture {
        runSql("""INSERT INTO place_media(id,server,folder,asset,remote_action,revision)
            VALUES(1,'srv','folder','asset','hidden',7)""")
        runSql("INSERT INTO place_manual VALUES(1,'manual',12,30,'private',1,0,1)")
        prepareStatement(PlaceSchema.checkLinkedEdit).use { it.setLong(1,1); it.executeUpdate() }
        runSql(PlaceSchema.project)
        assertEquals("0",read().single())
        assertEquals("1",read(PlaceFilter(section=Section.CONFLICTS)).single())
        assertEquals("private",read(PlaceFilter(section=Section.CONFLICTS),
            "SELECT name FROM hits JOIN place_manual USING(id)").single())
    }

    @Test fun verifiedReplicasAndScopes() = fixture {
        runSql("""INSERT INTO place_media(local_key,seen,mime,lat,lon,source,status,server,folder,asset)
            VALUES('k',1,'image/jpeg',1,2,'exif','indexed','srv','folder','asset')""")
        runSql(PlaceSchema.project)
        val query = "SELECT badge||':'||replica FROM hits"
        assertEquals("BOTH:b",read(sql=query).single())
        assertEquals("REMOTE:b",read(sql=query,seen=2).single())
        assertEquals("OFFLINE:b",read(sql=query,online=false).single())
        assertEquals("0",read(permitted=false).single())
        runSql("UPDATE place_media SET remote_action='original',remote_lat=5,remote_lon=6,city='Local'")
        assertEquals("5.0:6.0:sync:",read(sql="SELECT lat||':'||lon||':'||gps||':'||label FROM hits",
            permitted=false).single())
        val remote = PlaceFilter(bounds=Bounds(4.0,5.0,6.0,7.0))
        assertEquals("1",read(remote,permitted=false).single())
        assertEquals("0",read(remote,fullAccess=false).single())
        assertEquals("1",read(remote,fullAccess=false,seen=2).single())
        assertEquals("1",read(PlaceFilter(source=MediaSource.BACKUP_ONLY),seen=2).single())
        assertEquals("0",read(server="other").single())
        runSql("UPDATE manifest SET state='missing' WHERE destination='b'")
        assertEquals("OFFLINE:a",read(sql=query).single())
        runSql("UPDATE manifest SET state='deleted' WHERE destination='a'")
        assertEquals("MISSING:b",read(sql=query).single())
        assertEquals("0",read(PlaceFilter(source=MediaSource.BACKED_UP)).single())
        runSql("DELETE FROM authorized_folders")
        assertEquals("0",read().single())
    }

    @Test fun clusteringAndCombinedFilters() = fixture {
        runSql("""INSERT INTO place_media(local_key,seen,mime,lat,lon,source,status,album,captured)
            VALUES('a',1,'image/jpeg',10,179.9,'exif','indexed','A',1234),
            ('b',1,'image/jpeg',10,-179.9,'exif','indexed','A',1234),
            ('c',1,'image/jpeg',10,179.7,'exif','indexed','A',1234),
            ('d',1,'image/jpeg',10,179.7,'exif','indexed','A',1234),
            ('e',1,'video/mp4',10,1,'video','indexed','B',1234)""")
        runSql(PlaceSchema.project)
        runSql("UPDATE place_media SET world_y=.48")
        val f = PlaceFilter(bounds=Bounds(9.0,179.6,11.0,-179.0),album="A",start=1234,endExclusive=1235)
        assertEquals("4",read(f).single())
        assertEquals("4",read(f,fullAccess=false).single())
        runSql("UPDATE place_media SET region_state='S',district='D',region_city='City' WHERE local_key='b'")
        val regional=f.copy(state="S",district="D",city="City")
        assertEquals("1",read(regional).single())
        assertEquals("0",read(regional.copy(state="T")).single())
        assertEquals("0",read(regional,permitted=false).single())
        assertEquals("0",read(f,fullAccess=false,seen=2).single())
        assertEquals(2,read(f,Places.markerQuery(6.0)).size)
        assertEquals(3,read(f,Places.markerQuery(5000.0)).size)
        assertEquals("0",read(f.copy(video=true)).single())
        assertEquals("0",read(f.copy(start=1235)).single())
    }
}
