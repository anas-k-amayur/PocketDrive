package com.pocketdrive.mobile.places

/** Versions 4 and 5 of media-backup.db. SQLiteOpenHelper wraps creation and upgrade in a transaction. */
internal object PlaceSchema {
    val version4 = listOf(
        """CREATE TABLE place_media(
            id INTEGER PRIMARY KEY, local_key TEXT UNIQUE, signature TEXT, seen INTEGER,
            file_name TEXT, album TEXT, mime TEXT, captured INTEGER, utc_offset TEXT,
            status TEXT NOT NULL DEFAULT 'pending', attempts INTEGER NOT NULL DEFAULT 0,
            retry_at INTEGER NOT NULL DEFAULT 0, indexed_at INTEGER,
            lat REAL, lon REAL, altitude REAL, accuracy REAL, gps_time INTEGER, source TEXT,
            server TEXT, folder TEXT, asset TEXT, revision INTEGER DEFAULT 0,
            remote_status TEXT, remote_action TEXT, remote_lat REAL, remote_lon REAL, remote_name TEXT,
            effective_lat REAL, effective_lon REAL, effective_source TEXT,
            world_y REAL, unit_x REAL, unit_y REAL, unit_z REAL,
            country TEXT, city TEXT, dataset INTEGER, conflict INTEGER NOT NULL DEFAULT 0,
            UNIQUE(server, folder, asset),
            CHECK (effective_lat BETWEEN -90 AND 90 AND effective_lon BETWEEN -180 AND 180))""",
        """CREATE INDEX place_bbox ON place_media(effective_lat,effective_lon)""",
        """CREATE INDEX place_dates ON place_media(captured,id)""",
        """CREATE INDEX place_queue ON place_media(status,retry_at)""",
        """CREATE INDEX place_dataset ON place_media(dataset,id)""",
        """CREATE INDEX place_names ON place_media(country,city)""",
        """CREATE INDEX places_manifest ON manifest(server,folder_id,asset_id,state)""",
        """CREATE INDEX places_source ON manifest(server,folder_id,media_key,sha256)""",
        """CREATE TABLE place_manual(id INTEGER PRIMARY KEY REFERENCES place_media(id),
            action TEXT NOT NULL, lat REAL, lon REAL, name TEXT,
            dirty INTEGER NOT NULL DEFAULT 1, base INTEGER NOT NULL, version INTEGER NOT NULL)""",
        """CREATE TABLE place_cursor(server TEXT, folder TEXT, profile TEXT, revision INTEGER,
            PRIMARY KEY(server,folder,profile))""",
        """CREATE TABLE place_restore(server TEXT, folder TEXT, asset TEXT, local_key TEXT, signature TEXT,
            PRIMARY KEY(server,folder,asset))""",
        """CREATE TABLE place_excluded(album TEXT PRIMARY KEY)""",
        """CREATE TABLE place_saved(id INTEGER PRIMARY KEY, name TEXT, lat REAL, lon REAL, radius REAL, icon TEXT)""",
        """CREATE TABLE place_trip(id INTEGER PRIMARY KEY, name TEXT, automatic INTEGER)""",
        """CREATE TABLE place_member(trip INTEGER REFERENCES place_trip(id), id INTEGER REFERENCES place_media(id),
            PRIMARY KEY(trip,id))""",
        """CREATE INDEX place_member_media ON place_member(id,trip)""",
        """CREATE TABLE place_settings(name TEXT PRIMARY KEY, value TEXT)""",
    )

    val version5 = listOf(
        "ALTER TABLE place_media ADD COLUMN region_state TEXT",
        "ALTER TABLE place_media ADD COLUMN district TEXT",
        "ALTER TABLE place_media ADD COLUMN region_city TEXT",
        "CREATE INDEX place_regions ON place_media(region_state,district,region_city)",
        "UPDATE place_media SET dataset=0,city=NULL WHERE dataset>1",
    )
    val statements = version4 + version5

    // A pending local edit can predate the first backup association. The
    // server may already have a non-original decision that the phone has
    // never seen. Require conflict resolution before exposing or pushing it.
    const val checkLinkedEdit = """UPDATE place_media SET conflict=1
        WHERE id=? AND revision>0 AND remote_action IN ('manual','hidden','removed','deleted','clear')
        AND EXISTS (SELECT 1 FROM place_manual o WHERE o.id=place_media.id
                    AND o.dirty=1 AND o.base<>place_media.revision)"""

    // These columns form the indexed projection. All writers refresh them in the same transaction.
    // Privacy tombstones mask retained observations. A local clear can explicitly lift a remote override.
    const val project = """UPDATE place_media SET
        (effective_lat,effective_lon,effective_source) = (
            SELECT
            CASE WHEN a='manual' THEN x WHEN a IN ('hidden','removed','deleted') THEN NULL
                 ELSE coalesce(lat,rx) END,
            CASE WHEN a='manual' THEN y WHEN a IN ('hidden','removed','deleted') THEN NULL
                 ELSE coalesce(lon,ry) END,
            CASE WHEN a='manual' THEN 'manual' WHEN a IN ('hidden','removed','deleted') THEN NULL
                 WHEN lat IS NOT NULL THEN source WHEN rx IS NOT NULL THEN 'sync' END
            FROM (
                SELECT CASE WHEN p.conflict=1 AND p.remote_action IN ('removed','hidden','deleted')
                    THEN p.remote_action ELSE coalesce(m.action,p.remote_action,'original') END a,
                       p.lat,p.lon,p.source,
                       CASE WHEN m.id IS NULL THEN p.remote_lat ELSE m.lat END x,
                       CASE WHEN m.id IS NULL THEN p.remote_lon ELSE m.lon END y,
                       CASE WHEN p.remote_action IN ('original','sync','clear') THEN p.remote_lat END rx,
                       CASE WHEN p.remote_action IN ('original','sync','clear') THEN p.remote_lon END ry
                FROM place_media p LEFT JOIN place_manual m ON p.id=m.id WHERE p.id=place_media.id
            )
        ), country=NULL,city=NULL,region_state=NULL,district=NULL,region_city=NULL,dataset=NULL,world_y=NULL,unit_x=NULL,unit_y=NULL,unit_z=NULL """
}
