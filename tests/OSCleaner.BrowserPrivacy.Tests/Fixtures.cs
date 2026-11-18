using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OSCleaner.Core;

internal sealed class BrowserFixture
{
    public BrowserProfile Profile { get; }
    public BrowserDataKind Kind { get; }
    public string DatabasePath { get; }
    public BrowserPrivacyRequest Request => new(Profile, Kind);
    public string PrimaryTable => (Profile.Family, Kind) switch
    {
        (BrowserFamily.Chromium, BrowserDataKind.Cookies) => "cookies",
        (BrowserFamily.Chromium, BrowserDataKind.History) => "visits",
        (BrowserFamily.Firefox, BrowserDataKind.Cookies) => "moz_cookies",
        _ => "moz_historyvisits"
    };
    public long InitialRecords => Profile.Family == BrowserFamily.Firefox && Kind == BrowserDataKind.History ? 4 : 2;

    public BrowserFixture(string folder, BrowserFamily family, BrowserDataKind kind)
    {
        Directory.CreateDirectory(folder);
        Profile = new(Guid.NewGuid().ToString("N"), "Synthetic fixture browser", Path.GetFileName(folder), family, folder,
            ["NoBrowser_" + Guid.NewGuid().ToString("N")]);
        Kind = kind;
        if (family == BrowserFamily.Chromium && kind == BrowserDataKind.Cookies) Directory.CreateDirectory(Path.Combine(folder, "Network"));
        DatabasePath = BrowserProfileCatalog.GetDatabasePath(Profile, kind);
        using var connection = Open();
        Execute(connection, (family, kind) switch
        {
            (BrowserFamily.Chromium, BrowserDataKind.Cookies) => ChromiumCookies,
            (BrowserFamily.Chromium, BrowserDataKind.History) => ChromiumHistory,
            (BrowserFamily.Firefox, BrowserDataKind.Cookies) => FirefoxCookies,
            _ => FirefoxHistory
        });
        File.WriteAllText(Path.Combine(folder, family == BrowserFamily.Chromium ? "Bookmarks" : "logins.json"), "Synthetic preserved bookmark/login sentinel: " + Guid.NewGuid());
        File.WriteAllBytes(Path.Combine(folder, family == BrowserFamily.Chromium ? "Login Data" : "key4.db"), RandomNumberGenerator.GetBytes(256));
    }

    public SqliteConnection Open() => Open(DatabasePath);
    public static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
            Cache = SqliteCacheMode.Private, DefaultTimeout = 1
        }.ToString());
        connection.Open();
        Execute(connection, "PRAGMA foreign_keys = ON;");
        return connection;
    }
    public static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql; command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
    public static long Scalar(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql; command.Transaction = transaction;
        return Convert.ToInt64(command.ExecuteScalar());
    }
    public long Count()
    {
        using var connection = Open(); return Scalar(connection, "SELECT COUNT(*) FROM " + PrimaryTable);
    }
    public static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
    public string DatabaseHash() => HashFile(DatabasePath);
    public Dictionary<string, string> FileHashes() => Directory.GetFiles(Profile.RootPath, "*", SearchOption.AllDirectories)
        .ToDictionary(p => p, HashFile, StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ProtectedFileHashes() => Directory.GetFiles(Profile.RootPath)
        .Where(p => p != DatabasePath && !p.EndsWith("-shm") && !p.EndsWith("-wal") && !p.EndsWith("-journal"))
        .ToDictionary(p => p, HashFile, StringComparer.OrdinalIgnoreCase);
    public static string QuerySnapshot(SqliteConnection connection, string query, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand(); command.CommandText = query; command.Transaction = transaction;
        using var reader = command.ExecuteReader(); var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; ++i) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return JsonSerializer.Serialize(rows);
    }

    private const string ChromiumCookies = """
        CREATE TABLE meta(key LONGVARCHAR NOT NULL UNIQUE PRIMARY KEY, value LONGVARCHAR);
        INSERT INTO meta VALUES('version','24'),('last_compatible_version','24'),('fixture_setting','preserve');
        CREATE TABLE cookies(creation_utc INTEGER NOT NULL, host_key TEXT NOT NULL, top_frame_site_key TEXT NOT NULL DEFAULT '',
          name TEXT NOT NULL, value TEXT NOT NULL, encrypted_value BLOB NOT NULL, path TEXT NOT NULL,
          expires_utc INTEGER NOT NULL, is_secure INTEGER NOT NULL, is_httponly INTEGER NOT NULL,
          last_access_utc INTEGER NOT NULL, has_expires INTEGER DEFAULT 1, is_persistent INTEGER DEFAULT 1,
          priority INTEGER DEFAULT 1, samesite INTEGER DEFAULT -1, source_scheme INTEGER DEFAULT 2,
          source_port INTEGER DEFAULT 443, last_update_utc INTEGER DEFAULT 1, source_type INTEGER DEFAULT 1,
          has_cross_site_ancestor INTEGER DEFAULT 0);
        CREATE UNIQUE INDEX cookies_unique_index ON cookies(host_key,top_frame_site_key,has_cross_site_ancestor,name,path,source_scheme,source_port);
        INSERT INTO cookies(creation_utc,host_key,name,value,encrypted_value,path,expires_utc,is_secure,is_httponly,last_access_utc)
          VALUES(1,'.fixture.invalid','session','',X'001122','/',999999999,1,1,2),
                (3,'.other.invalid','tracking','',X'AABBCC','/',999999999,1,0,4);
        """;

    private const string ChromiumHistory = """
        CREATE TABLE meta(key LONGVARCHAR NOT NULL UNIQUE PRIMARY KEY, value LONGVARCHAR);
        INSERT INTO meta VALUES('version','70'),('last_compatible_version','16'),('fixture_setting','preserve');
        CREATE TABLE urls(id INTEGER PRIMARY KEY AUTOINCREMENT,url LONGVARCHAR,title LONGVARCHAR,visit_count INTEGER,typed_count INTEGER,last_visit_time INTEGER,hidden INTEGER);
        CREATE TABLE visits(id INTEGER PRIMARY KEY,url INTEGER,visit_time INTEGER,from_visit INTEGER,transition INTEGER,visit_duration INTEGER DEFAULT 0);
        CREATE INDEX visits_url_index ON visits(url);
        INSERT INTO urls VALUES(1,'https://fixture.invalid/','First',1,1,100,0),(2,'https://other.invalid/','Second',1,0,200,0);
        INSERT INTO visits VALUES(1,1,100,0,1,10),(2,2,200,1,1,20);
        CREATE TABLE visit_source(id INTEGER PRIMARY KEY,source INTEGER); INSERT INTO visit_source VALUES(1,1);
        CREATE TABLE keyword_search_terms(keyword_id INTEGER,url_id INTEGER,term TEXT,normalized_term TEXT); INSERT INTO keyword_search_terms VALUES(1,1,'private query','private query');
        CREATE TABLE segments(id INTEGER PRIMARY KEY,name TEXT,url_id INTEGER); INSERT INTO segments VALUES(1,'segment',1);
        CREATE TABLE segment_usage(id INTEGER PRIMARY KEY,segment_id INTEGER,time_slot INTEGER,visit_count INTEGER); INSERT INTO segment_usage VALUES(1,1,100,1);
        CREATE TABLE content_annotations(visit_id INTEGER PRIMARY KEY,content TEXT); INSERT INTO content_annotations VALUES(1,'private annotation');
        CREATE TABLE context_annotations(visit_id INTEGER PRIMARY KEY,context TEXT); INSERT INTO context_annotations VALUES(1,'private context');
        CREATE TABLE clusters(cluster_id INTEGER PRIMARY KEY,label TEXT); INSERT INTO clusters VALUES(1,'private cluster');
        CREATE TABLE clusters_and_visits(cluster_id INTEGER,visit_id INTEGER); INSERT INTO clusters_and_visits VALUES(1,1);
        CREATE TABLE cluster_keywords(cluster_id INTEGER,keyword TEXT); INSERT INTO cluster_keywords VALUES(1,'private keyword');
        CREATE TABLE cluster_visit_duplicates(visit_id INTEGER,duplicate_visit_id INTEGER); INSERT INTO cluster_visit_duplicates VALUES(1,2);
        CREATE TABLE visited_links(id INTEGER PRIMARY KEY,link_url_id INTEGER,top_level_url TEXT,frame_url TEXT,visit_count INTEGER); INSERT INTO visited_links VALUES(1,1,'https://top.invalid/','https://frame.invalid/',1);
        CREATE TABLE history_sync_metadata(storage_key TEXT PRIMARY KEY,value BLOB); INSERT INTO history_sync_metadata VALUES('history-key',X'01');
        CREATE TABLE typed_url_sync_metadata(storage_key TEXT PRIMARY KEY,value BLOB); INSERT INTO typed_url_sync_metadata VALUES('typed-key',X'02');
        CREATE TABLE downloads(id INTEGER PRIMARY KEY,guid TEXT,current_path TEXT,target_path TEXT,received_bytes INTEGER,total_bytes INTEGER,state INTEGER);
        INSERT INTO downloads VALUES(5,'download-guid','D:/synthetic/file.zip','D:/synthetic/file.zip',1234,1234,1);
        CREATE TABLE downloads_url_chains(id INTEGER,chain_index INTEGER,url TEXT); INSERT INTO downloads_url_chains VALUES(5,0,'https://download.invalid/file.zip');
        CREATE TABLE downloads_slices(download_id INTEGER,offset INTEGER,received_bytes INTEGER); INSERT INTO downloads_slices VALUES(5,0,1234);
        """;

    private const string FirefoxCookies = """
        PRAGMA user_version = 17;
        CREATE TABLE moz_cookies(id INTEGER PRIMARY KEY,originAttributes TEXT NOT NULL DEFAULT '',name TEXT,value TEXT,host TEXT,path TEXT,
          expiry INTEGER,lastAccessed INTEGER,creationTime INTEGER,isSecure INTEGER,isHttpOnly INTEGER,inBrowserElement INTEGER DEFAULT 0,
          sameSite INTEGER DEFAULT 0,rawSameSite INTEGER DEFAULT 0,schemeMap INTEGER DEFAULT 2,isPartitionedAttributeSet INTEGER DEFAULT 0);
        CREATE UNIQUE INDEX moz_uniqueid ON moz_cookies(name,host,path,originAttributes);
        INSERT INTO moz_cookies VALUES(1,'','session','synthetic-value','.fixture.invalid','/',999999999,1,1,1,1,0,1,1,2,0),
          (2,'^userContextId=1','session','other-container','.fixture.invalid','/',999999999,2,2,1,1,0,1,1,2,0);
        """;

    private const string FirefoxHistory = """
        PRAGMA user_version = 88;
        CREATE TABLE moz_origins(id INTEGER PRIMARY KEY,prefix TEXT,host TEXT,frecency INTEGER,recalc_frecency INTEGER DEFAULT 0,alt_frecency INTEGER,recalc_alt_frecency INTEGER DEFAULT 0);
        INSERT INTO moz_origins VALUES(1,'https://','bookmark.invalid',100,0,100,0),(2,'https://','history.invalid',200,0,200,0),(3,'https://','keyword.invalid',300,0,300,0),(4,'https://','foreign.invalid',400,0,400,0);
        CREATE TABLE moz_places(id INTEGER PRIMARY KEY,url TEXT,title TEXT,visit_count INTEGER,hidden INTEGER,typed INTEGER,frecency INTEGER,
          last_visit_date INTEGER,guid TEXT,foreign_count INTEGER,origin_id INTEGER REFERENCES moz_origins(id),
          recalc_frecency INTEGER DEFAULT 0,alt_frecency INTEGER,recalc_alt_frecency INTEGER DEFAULT 0,description TEXT);
        INSERT INTO moz_places VALUES(1,'https://bookmark.invalid/','Bookmark page',1,0,1,100,100,'bookmarkGuid',0,1,0,100,0,'bookmark description'),
          (2,'https://history.invalid/','History only',1,0,1,200,200,'historyGuid_',0,2,0,200,0,'history description'),
          (3,'https://keyword.invalid/','Keyword page',1,0,1,300,300,'keywordGuid_',0,3,0,300,0,'keyword description'),
          (4,'https://foreign.invalid/','Foreign ref',1,0,1,400,400,'foreignGuid_',1,4,0,400,0,'foreign description');
        CREATE TABLE moz_historyvisits(id INTEGER PRIMARY KEY,from_visit INTEGER,place_id INTEGER,visit_date INTEGER,visit_type INTEGER,session INTEGER);
        INSERT INTO moz_historyvisits VALUES(1,0,1,100,1,1),(2,1,2,200,1,1),(3,2,3,300,1,1),(4,3,4,400,1,1);
        CREATE TABLE moz_bookmarks(id INTEGER PRIMARY KEY,type INTEGER,fk INTEGER,parent INTEGER,position INTEGER,title TEXT,guid TEXT,dateAdded INTEGER,lastModified INTEGER,syncStatus INTEGER,syncChangeCounter INTEGER);
        INSERT INTO moz_bookmarks VALUES(1,2,NULL,0,0,'Bookmarks','root________',1,2,1,0),(2,1,1,1,0,'Saved bookmark','bookmark____',3,4,1,0);
        CREATE TABLE moz_keywords(id INTEGER PRIMARY KEY,keyword TEXT,place_id INTEGER,post_data TEXT); INSERT INTO moz_keywords VALUES(1,'fixture',3,'q=%s');
        CREATE TABLE moz_bookmarks_deleted(guid TEXT,dateRemoved INTEGER); INSERT INTO moz_bookmarks_deleted VALUES('deleted_____',5);
        CREATE TABLE moz_places_extra(place_id INTEGER PRIMARY KEY REFERENCES moz_places(id) ON DELETE CASCADE,sync_json TEXT);
        INSERT INTO moz_places_extra VALUES(1,'{"bookmarkSetting":true}'),(2,'{"privateHistory":true}');
        CREATE TABLE moz_historyvisits_extra(visit_id INTEGER PRIMARY KEY REFERENCES moz_historyvisits(id) ON DELETE CASCADE,sync_json TEXT);
        INSERT INTO moz_historyvisits_extra VALUES(1,'{"privateVisit":true}');
        CREATE TABLE moz_inputhistory(place_id INTEGER,input TEXT,use_count REAL); INSERT INTO moz_inputhistory VALUES(2,'private input',2.5);
        CREATE TABLE moz_anno_attributes(id INTEGER PRIMARY KEY,name TEXT); INSERT INTO moz_anno_attributes VALUES(1,'bookmark-annotation'),(2,'history-annotation');
        CREATE TABLE moz_annos(id INTEGER PRIMARY KEY,place_id INTEGER,anno_attribute_id INTEGER,content TEXT);
        INSERT INTO moz_annos VALUES(1,1,1,'keep bookmark annotation'),(2,2,2,'remove history annotation');
        CREATE TABLE moz_items_annos(id INTEGER PRIMARY KEY,item_id INTEGER,anno_attribute_id INTEGER,content TEXT); INSERT INTO moz_items_annos VALUES(1,2,1,'keep item annotation');
        CREATE TABLE moz_meta(key TEXT PRIMARY KEY,value NOT NULL); INSERT INTO moz_meta VALUES('origin_frecency_count',4),('origin_frecency_sum',1000),('origin_frecency_sum_of_squares',300000),('bookmark_setting','keep');
        CREATE TABLE moz_places_metadata_search_queries(id INTEGER PRIMARY KEY,terms TEXT); INSERT INTO moz_places_metadata_search_queries VALUES(1,'private query');
        CREATE TABLE moz_places_metadata(id INTEGER PRIMARY KEY,place_id INTEGER NOT NULL REFERENCES moz_places(id) ON DELETE CASCADE,
          referrer_place_id INTEGER REFERENCES moz_places(id) ON DELETE CASCADE,search_query_id INTEGER REFERENCES moz_places_metadata_search_queries(id) ON DELETE CASCADE);
        INSERT INTO moz_places_metadata VALUES(1,2,1,1);
        CREATE TABLE moz_previews_tombstones(hash TEXT); INSERT INTO moz_previews_tombstones VALUES('preserved-tombstone');
        CREATE TABLE moz_newtab_story_click(feature TEXT,timestamp_s INTEGER); INSERT INTO moz_newtab_story_click VALUES('story',10);
        CREATE TABLE moz_newtab_story_impression(feature TEXT,timestamp_s INTEGER); INSERT INTO moz_newtab_story_impression VALUES('story',9);
        CREATE TABLE moz_newtab_shortcuts_interaction(id INTEGER PRIMARY KEY,place_id INTEGER REFERENCES moz_places(id) ON DELETE CASCADE,event_type INTEGER,timestamp_s INTEGER);
        INSERT INTO moz_newtab_shortcuts_interaction VALUES(1,2,1,10);
        """;
}
