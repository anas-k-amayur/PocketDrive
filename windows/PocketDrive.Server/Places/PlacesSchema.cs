using Microsoft.Data.Sqlite;

namespace PocketDrive.Server;

internal static class PlacesSchema
{
    public static void AddAdministrativeAreas(SqliteCommand cmd)
    {
        cmd.CommandText = """
            ALTER TABLE place_cache ADD COLUMN region_state TEXT;
            ALTER TABLE place_cache ADD COLUMN district TEXT;
            ALTER TABLE place_cache ADD COLUMN city TEXT;
            CREATE INDEX places_regions ON place_cache(region_state,district,city);
            DELETE FROM place_cache;
            PRAGMA user_version=5;
            """;
        cmd.ExecuteNonQuery();
    }

    public static void Install(SqliteCommand cmd)
    {
        cmd.CommandText = """
            CREATE TABLE places_preferences(
              profile_id TEXT PRIMARY KEY REFERENCES user_profiles(profile_id) ON DELETE CASCADE,
              enabled INTEGER NOT NULL, paused INTEGER NOT NULL, sync INTEGER NOT NULL,
              identify INTEGER NOT NULL, timeline INTEGER NOT NULL, suggestions INTEGER NOT NULL
            );
            CREATE TABLE places_exclusions(
              profile_id TEXT NOT NULL REFERENCES user_profiles(profile_id) ON DELETE CASCADE,
              folder_id TEXT NOT NULL REFERENCES user_folders(folder_id) ON DELETE CASCADE,
              PRIMARY KEY(profile_id,folder_id)
            );
            CREATE TABLE places_sequence(value INTEGER NOT NULL);
            INSERT INTO places_sequence VALUES(0);
            CREATE TABLE media_location(
              id INTEGER PRIMARY KEY,
              asset_id TEXT NOT NULL UNIQUE REFERENCES media_assets(asset_id) ON DELETE CASCADE,
              native_lat REAL, native_lon REAL, altitude REAL, accuracy REAL, gps_time INTEGER,
              capture INTEGER, utc_offset TEXT, native_source TEXT,
              sync_lat REAL, sync_lon REAL, manual_lat REAL, manual_lon REAL, place_name TEXT,
              action TEXT NOT NULL DEFAULT 'original',
              status TEXT NOT NULL DEFAULT 'pending',
              source_revision TEXT, metadata_version INTEGER NOT NULL DEFAULT 1,
              attempts INTEGER NOT NULL DEFAULT 0, next_retry INTEGER NOT NULL DEFAULT 0,
              indexed_at INTEGER, revision INTEGER, updated_at INTEGER, geocoded INTEGER DEFAULT 0,
              lat REAL GENERATED ALWAYS AS (CASE action WHEN 'hidden' THEN NULL WHEN 'removed' THEN NULL
                WHEN 'manual' THEN manual_lat ELSE coalesce(native_lat,sync_lat) END) STORED,
              lon REAL GENERATED ALWAYS AS (CASE action WHEN 'hidden' THEN NULL WHEN 'removed' THEN NULL
                WHEN 'manual' THEN manual_lon ELSE coalesce(native_lon,sync_lon) END) STORED,
              source TEXT GENERATED ALWAYS AS (CASE WHEN lat IS NULL THEN 'none' WHEN action='manual' THEN 'manual'
                WHEN native_lat IS NOT NULL THEN native_source ELSE 'sync' END) STORED,
              CHECK ((lat IS NULL AND lon IS NULL) OR (lat IS NOT NULL AND lon IS NOT NULL
                  AND lat BETWEEN -90 AND 90 AND lon BETWEEN -180 AND 180))
            );
            CREATE INDEX places_box ON media_location(lat,lon);
            CREATE INDEX places_queue ON media_location(status,next_retry);
            CREATE INDEX places_geocode ON media_location(geocoded,id) WHERE lat IS NOT NULL;
            CREATE UNIQUE INDEX places_changed ON media_location(revision);
            CREATE INDEX places_named ON media_location(place_name COLLATE NOCASE);
            CREATE TABLE place_cache(
              id INTEGER PRIMARY KEY REFERENCES media_location(id) ON DELETE CASCADE, country TEXT, town TEXT, dataset TEXT NOT NULL
            );
            CREATE INDEX places_countries ON place_cache(country);
            CREATE TRIGGER places_added AFTER INSERT ON media_location BEGIN
              UPDATE places_sequence SET value=value+1;
              UPDATE media_location SET revision=(SELECT value FROM places_sequence),updated_at=unixepoch()
                WHERE id=NEW.id;
            END;
            CREATE TRIGGER places_updated AFTER UPDATE OF status, native_lat, sync_lat, action, manual_lat, place_name
              ON media_location BEGIN
              UPDATE places_sequence SET value=value+1;
              UPDATE media_location SET revision=(SELECT value FROM places_sequence),updated_at=unixepoch()
                WHERE id=NEW.id;
              DELETE FROM place_cache WHERE id=NEW.id AND (NEW.lat IS NOT OLD.lat OR NEW.lon IS NOT OLD.lon);
              UPDATE media_location SET geocoded=0 WHERE id=NEW.id AND (NEW.lat IS NOT OLD.lat OR NEW.lon IS NOT OLD.lon);
            END;
            CREATE TRIGGER places_uncached AFTER DELETE ON place_cache BEGIN
              UPDATE media_location SET geocoded=0 WHERE id=OLD.id;
            END;
            CREATE TRIGGER places_new_asset AFTER INSERT ON media_replicas WHEN NEW.state='verified' BEGIN
              INSERT OR IGNORE INTO media_location(asset_id)
                SELECT a.asset_id FROM media_assets a JOIN places_preferences p ON a.profile_id=p.profile_id
                WHERE a.asset_id=NEW.asset_id AND (p.enabled=1 OR p.sync=1)
                  AND NOT EXISTS(SELECT 1 FROM places_exclusions e WHERE e.profile_id=a.profile_id AND e.folder_id=a.folder_id);
            END;
            CREATE TRIGGER places_replica_changed AFTER UPDATE OF state ON media_replicas
              WHEN NEW.state<>OLD.state AND NEW.state IN ('deleted','verified') BEGIN
              UPDATE media_location SET status=CASE WHEN NEW.state='deleted' THEN 'deleted'
                 WHEN status IN ('deleted','unavailable') THEN 'pending' ELSE status END,next_retry=0
               WHERE asset_id=NEW.asset_id AND (NEW.state='verified' OR NOT EXISTS(
                 SELECT 1 FROM media_replicas WHERE asset_id=NEW.asset_id AND state<>'deleted'));
            END;
            CREATE TRIGGER places_content_changed AFTER UPDATE OF sha256,modified_at ON media_assets
              WHEN NEW.sha256<>OLD.sha256 OR NEW.modified_at<>OLD.modified_at BEGIN
              UPDATE media_location SET status='pending',attempts=0,next_retry=0
                WHERE asset_id=NEW.asset_id AND status<>'deleted' AND action<>'removed';
            END;
            CREATE TABLE saved_places(
              id TEXT PRIMARY KEY, profile_id TEXT NOT NULL REFERENCES user_profiles(profile_id) ON DELETE CASCADE,
              name TEXT NOT NULL, lat REAL NOT NULL, lon REAL NOT NULL, radius REAL NOT NULL, icon TEXT
            );
            CREATE INDEX saved_profile ON saved_places(profile_id,name);
            CREATE TABLE place_trips(
              id TEXT PRIMARY KEY, profile_id TEXT NOT NULL REFERENCES user_profiles(profile_id) ON DELETE CASCADE,
              name TEXT NOT NULL, automatic INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE trip_members(
              trip_id TEXT NOT NULL REFERENCES place_trips(id) ON DELETE CASCADE,
              asset_id TEXT NOT NULL REFERENCES media_assets(asset_id) ON DELETE CASCADE, PRIMARY KEY(trip_id,asset_id)
            );
            CREATE INDEX trip_assets ON trip_members(asset_id);
            PRAGMA user_version=4;
            """;
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT sqlite_compileoption_used('ENABLE_RTREE')";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) return;
        cmd.CommandText = """
            CREATE VIRTUAL TABLE place_bounds USING rtree(id,min_lat,max_lat,min_lon,max_lon);
            CREATE TRIGGER bounds_insert AFTER INSERT ON media_location WHEN NEW.lat IS NOT NULL BEGIN
              INSERT INTO place_bounds VALUES(NEW.id,NEW.lat,NEW.lat,NEW.lon,NEW.lon);
            END;
            CREATE TRIGGER bounds_update AFTER UPDATE ON media_location
              WHEN NEW.lat IS NOT OLD.lat OR NEW.lon IS NOT OLD.lon BEGIN
              DELETE FROM place_bounds WHERE id=NEW.id;
              INSERT INTO place_bounds SELECT NEW.id,NEW.lat,NEW.lat,NEW.lon,NEW.lon WHERE NEW.lat IS NOT NULL;
            END;
            CREATE TRIGGER bounds_delete AFTER DELETE ON media_location BEGIN
              DELETE FROM place_bounds WHERE id=OLD.id;
            END;
            """;
        cmd.ExecuteNonQuery();
    }
}
