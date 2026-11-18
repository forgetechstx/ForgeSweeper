using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace OSCleaner.Core;

public sealed record SqlInspection(long Records, int SchemaVersion, string SchemaFingerprint, long KeptRecords = 0);

/// <summary>
/// SQL-only browser cleanup. The caller owns the exclusive connection, transaction and commit.
/// This deliberately never opens password stores, removes databases, or follows filesystem paths.
/// </summary>
public static class BrowserPrivacySql
{
    // Schema references: Chromium components/history/core/browser and
    // net/extras/sqlite/sqlite_persistent_cookie_store.cc; Mozilla
    // toolkit/components/places/{nsPlacesTables.h,History.sys.mjs} and
    // netwerk/cookie/CookiePersistentStorage.cpp. Reviewed 2026-11-10.
    // Future versions and additional tables are refused until reviewed.
    private static readonly Dictionary<string, string[]> ChromiumHistory = new(StringComparer.Ordinal)
    {
        ["meta"] = ["key", "value"],
        ["urls"] = ["id", "url", "title", "visit_count", "typed_count", "last_visit_time", "hidden"],
        ["visits"] = ["id", "url", "visit_time", "from_visit", "transition"],
        ["visit_source"] = ["id", "source"],
        ["keyword_search_terms"] = ["keyword_id", "url_id", "term"],
        ["segments"] = ["id", "name", "url_id"],
        ["segment_usage"] = ["id", "segment_id", "time_slot", "visit_count"],
        ["content_annotations"] = ["visit_id"],
        ["context_annotations"] = ["visit_id"],
        ["clusters"] = ["cluster_id"],
        ["clusters_and_visits"] = ["cluster_id", "visit_id"],
        ["cluster_keywords"] = ["cluster_id", "keyword"],
        ["cluster_visit_duplicates"] = ["visit_id", "duplicate_visit_id"],
        ["visited_links"] = ["id", "link_url_id", "top_level_url", "frame_url", "visit_count"],
        ["history_sync_metadata"] = ["storage_key", "value"],
        ["typed_url_sync_metadata"] = ["storage_key", "value"],
        ["journeys"] = ["journey_id", "title", "creation_time_micros"],
        ["journey_history_entries"] = ["journey_id", "visit_timestamp_micros"],
        ["journey_continuation_queries"] = ["id", "journey_id", "title", "prompt"],
        ["journey_collections"] = ["journey_id", "position", "title"],
        ["journey_collection_items"] = ["journey_id", "collection_position", "item_position"],
        ["journey_sync_metadata"] = ["storage_key", "value"],
        ["downloads"] = ["id"],
        ["downloads_url_chains"] = ["id", "chain_index", "url"],
        ["downloads_slices"] = ["download_id", "offset", "received_bytes"]
    };

    private static readonly Dictionary<string, string[]> FirefoxHistory = new(StringComparer.Ordinal)
    {
        ["moz_places"] = ["id", "url", "title", "visit_count", "hidden", "typed", "frecency", "last_visit_date", "guid", "foreign_count"],
        ["moz_historyvisits"] = ["id", "place_id", "visit_date"],
        ["moz_bookmarks"] = ["id", "type", "fk", "parent", "position", "title", "guid"],
        ["moz_keywords"] = ["id", "keyword", "place_id", "post_data"],
        ["moz_bookmarks_deleted"] = ["guid", "dateRemoved"],
        ["moz_places_extra"] = ["place_id", "sync_json"],
        ["moz_historyvisits_extra"] = ["visit_id", "sync_json"],
        ["moz_inputhistory"] = ["place_id", "input", "use_count"],
        ["moz_annos"] = ["id", "place_id", "anno_attribute_id", "content"],
        ["moz_anno_attributes"] = ["id", "name"],
        ["moz_items_annos"] = ["id", "item_id", "anno_attribute_id", "content"],
        ["moz_origins"] = ["id", "prefix", "host", "frecency"],
        ["moz_meta"] = ["key", "value"],
        ["moz_places_metadata"] = ["id", "place_id"],
        ["moz_places_metadata_search_queries"] = ["id", "terms"],
        ["moz_previews_tombstones"] = ["hash"],
        ["moz_newtab_story_click"] = ["feature", "timestamp_s"],
        ["moz_newtab_story_impression"] = ["feature", "timestamp_s"],
        ["moz_newtab_shortcuts_interaction"] = ["id", "place_id", "event_type", "timestamp_s"]
    };

    private static readonly Dictionary<string, string[]> ChromiumCookies = new(StringComparer.Ordinal)
    {
        ["meta"] = ["key", "value"],
        ["cookies"] = ["creation_utc", "host_key", "name", "value", "encrypted_value", "path", "expires_utc", "is_secure", "is_httponly", "last_access_utc"]
    };

    private static readonly Dictionary<string, string[]> FirefoxCookies = new(StringComparer.Ordinal)
    {
        ["moz_cookies"] = ["id", "name", "value", "host", "path", "expiry", "originAttributes"]
    };

    private static readonly HashSet<string> PlaceHistoryColumns = new(StringComparer.Ordinal)
    {
        "visit_count", "typed", "last_visit_date", "frecency", "recalc_frecency", "alt_frecency", "recalc_alt_frecency"
    };

    private const string KeepPlace = "(p.foreign_count > 0 OR EXISTS (SELECT 1 FROM moz_bookmarks b WHERE b.fk = p.id) OR EXISTS (SELECT 1 FROM moz_keywords k WHERE k.place_id = p.id))";

    public static SqlInspection Inspect(SqliteConnection connection, BrowserDataKind kind,
        BrowserFamily family, SqliteTransaction? transaction = null, IReadOnlyList<string>? keepDomains = null)
    {
        ConfigureKeep(connection, keepDomains);
        var schema = Validate(connection, transaction, kind, family, CancellationToken.None);
        return new(CountRecords(connection, transaction, kind, family, CancellationToken.None),
            schema.Version, schema.Fingerprint, kind == BrowserDataKind.Cookies ? Scalar(connection, transaction, $"SELECT COUNT(*) FROM {CookieTable(family)} WHERE ocs_keep_cookie({CookieHost(family)})", CancellationToken.None) : 0);
    }

    public static long Clean(SqliteConnection connection, SqliteTransaction transaction,
        BrowserDataKind kind, BrowserFamily family, CancellationToken cancellationToken, IReadOnlyList<string>? keepDomains = null)
    {
        ConfigureKeep(connection, keepDomains);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
            throw new InvalidOperationException("Browser cleanup requires an active transaction on its own connection.");

        var schema = Validate(connection, transaction, kind, family, cancellationToken);
        var records = CountRecords(connection, transaction, kind, family, cancellationToken);
        var protectedQueries = ProtectedQueries(schema, kind, family);
        if (kind == BrowserDataKind.Cookies)
            protectedQueries.Add($"SELECT * FROM {CookieTable(family)} WHERE ocs_keep_cookie({CookieHost(family)}) ORDER BY {OrderColumns(schema, CookieTable(family), "")}");
        var protectedBefore = HashQueries(connection, transaction, protectedQueries, cancellationToken);

        if (kind == BrowserDataKind.Cookies)
        {
            Execute(connection, transaction,
                $"DELETE FROM {CookieTable(family)} WHERE NOT ocs_keep_cookie({CookieHost(family)})", cancellationToken);
        }
        else if (family == BrowserFamily.Chromium)
        {
            // These are browsing history tables only. Download records and their URLs stay intact.
            string[] order = ["journey_collection_items", "journey_collections", "journey_continuation_queries",
                "journey_history_entries", "journey_sync_metadata", "journeys", "cluster_visit_duplicates",
                "cluster_keywords", "clusters_and_visits", "clusters", "content_annotations", "context_annotations",
                "visit_source", "keyword_search_terms", "segment_usage", "segments", "visited_links",
                "history_sync_metadata", "typed_url_sync_metadata", "visits", "urls"];
            foreach (var table in order) DeleteOptional(connection, transaction, schema, table, cancellationToken);
        }
        else
        {
            CleanFirefoxHistory(connection, transaction, schema, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var protectedAfter = HashQueries(connection, transaction, protectedQueries, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(protectedBefore, protectedAfter))
            throw new InvalidOperationException("Protected bookmark, annotation, download or browser settings data changed. Cleanup must be rolled back.");
        if (CountRecords(connection, transaction, kind, family, cancellationToken) != 0)
            throw new InvalidOperationException("The browser database did not clear as expected. Cleanup must be rolled back.");
        return records;
    }

    private static void CleanFirefoxHistory(SqliteConnection connection, SqliteTransaction transaction,
        Schema schema, CancellationToken token)
    {
        // Browser TEMP triggers do not exist in our connection. Maintain the affected relationships
        // explicitly, and retain actual bookmark/keyword references even if foreign_count is stale.
        foreach (var table in new[] { "moz_historyvisits_extra", "moz_places_metadata",
                     "moz_places_metadata_search_queries", "moz_newtab_shortcuts_interaction",
                     "moz_newtab_story_click", "moz_newtab_story_impression", "moz_historyvisits", "moz_inputhistory" })
            DeleteOptional(connection, transaction, schema, table, token);

        foreach (var table in new[] { "moz_annos", "moz_places_extra" })
        {
            if (schema.Tables.ContainsKey(table))
                Execute(connection, transaction,
                    $"DELETE FROM {Quote(table)} WHERE NOT EXISTS (SELECT 1 FROM moz_places p WHERE p.id = {Quote(table)}.place_id AND {KeepPlace})", token);
        }

        Execute(connection, transaction, $"DELETE FROM moz_places AS p WHERE NOT {KeepPlace}", token);
        var changes = new List<string> { "visit_count = 0", "typed = 0", "last_visit_date = NULL", "frecency = -1" };
        AddIfColumn(schema, "moz_places", changes, "recalc_frecency", "1");
        AddIfColumn(schema, "moz_places", changes, "alt_frecency", "NULL");
        AddIfColumn(schema, "moz_places", changes, "recalc_alt_frecency", "1");
        Execute(connection, transaction, "UPDATE moz_places SET " + string.Join(", ", changes), token);

        if (schema.Tables.ContainsKey("moz_origins"))
        {
            Execute(connection, transaction,
                "DELETE FROM moz_origins WHERE NOT EXISTS (SELECT 1 FROM moz_places WHERE origin_id = moz_origins.id)", token);
            changes = ["frecency = 0"];
            AddIfColumn(schema, "moz_origins", changes, "recalc_frecency", "1");
            AddIfColumn(schema, "moz_origins", changes, "alt_frecency", "NULL");
            AddIfColumn(schema, "moz_origins", changes, "recalc_alt_frecency", "1");
            Execute(connection, transaction, "UPDATE moz_origins SET " + string.Join(", ", changes), token);
            if (schema.Tables.ContainsKey("moz_meta"))
                Execute(connection, transaction,
                    "UPDATE moz_meta SET value = 0 WHERE key IN ('origin_frecency_count','origin_frecency_sum','origin_frecency_sum_of_squares')", token);
        }
    }

    private static List<string> ProtectedQueries(Schema schema, BrowserDataKind kind, BrowserFamily family)
    {
        var queries = new List<string>();
        if (family == BrowserFamily.Chromium)
        {
            AddWholeTable("meta");
            if (kind == BrowserDataKind.History)
                foreach (var table in new[] { "downloads", "downloads_url_chains", "downloads_slices" }) AddWholeTable(table);
        }
        else if (kind == BrowserDataKind.History)
        {
            foreach (var table in new[] { "moz_bookmarks", "moz_bookmarks_deleted", "moz_keywords",
                         "moz_items_annos", "moz_anno_attributes", "moz_previews_tombstones" }) AddWholeTable(table);
            var columns = schema.Tables["moz_places"].Where(c => !PlaceHistoryColumns.Contains(c)).ToArray();
            queries.Add($"SELECT {string.Join(",", columns.Select(c => "p." + Quote(c)))} FROM moz_places p WHERE {KeepPlace} ORDER BY p.id");
            foreach (var table in new[] { "moz_annos", "moz_places_extra" })
            {
                if (schema.Tables.ContainsKey(table))
                    queries.Add($"SELECT a.* FROM {Quote(table)} a WHERE EXISTS (SELECT 1 FROM moz_places p WHERE p.id = a.place_id AND {KeepPlace}) ORDER BY {OrderColumns(schema, table, "a.")}");
            }
            if (schema.Tables.ContainsKey("moz_meta"))
                queries.Add("SELECT * FROM moz_meta WHERE key NOT IN ('origin_frecency_count','origin_frecency_sum','origin_frecency_sum_of_squares') ORDER BY key");
            if (schema.Tables.ContainsKey("moz_origins"))
            {
                var identity = schema.Tables["moz_origins"].Where(c => c is not ("frecency" or "recalc_frecency" or "alt_frecency" or "recalc_alt_frecency")).ToArray();
                queries.Add($"SELECT {string.Join(",", identity.Select(c => "o." + Quote(c)))} FROM moz_origins o WHERE EXISTS (SELECT 1 FROM moz_places p WHERE p.origin_id = o.id AND {KeepPlace}) ORDER BY o.id");
            }
        }
        return queries;

        void AddWholeTable(string table)
        {
            if (schema.Tables.ContainsKey(table))
                queries.Add($"SELECT * FROM {Quote(table)} ORDER BY {OrderColumns(schema, table)}");
        }
    }

    private static Schema Validate(SqliteConnection connection, SqliteTransaction? transaction,
        BrowserDataKind kind, BrowserFamily family, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!Enum.IsDefined(kind) || !Enum.IsDefined(family)) throw new ArgumentOutOfRangeException(nameof(kind));
        var allowed = (family, kind) switch
        {
            (BrowserFamily.Chromium, BrowserDataKind.Cookies) => ChromiumCookies,
            (BrowserFamily.Chromium, BrowserDataKind.History) => ChromiumHistory,
            (BrowserFamily.Firefox, BrowserDataKind.Cookies) => FirefoxCookies,
            _ => FirefoxHistory
        };
        var tables = new Dictionary<string, string[]>(StringComparer.Ordinal);
        using (var command = Command(connection, transaction,
                   "SELECT type,name,tbl_name,sql FROM main.sqlite_schema ORDER BY type,name", token))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var type = reader.GetString(0);
                var name = reader.GetString(1);
                var table = reader.GetString(2);
                var sql = reader.IsDBNull(3) ? "" : reader.GetString(3);
                if (type is "trigger" or "view" || sql.Contains("VIRTUAL TABLE", StringComparison.OrdinalIgnoreCase))
                    throw Unsupported("The database contains a custom trigger, view or virtual table");
                if (type == "table")
                {
                    if (IsInternalTable(name)) continue;
                    if (!allowed.ContainsKey(name)) throw Unsupported($"Unrecognized table '{name}'");
                    tables.Add(name, []);
                }
                else if (type != "index" || (!allowed.ContainsKey(table) && !IsInternalTable(table)))
                    throw Unsupported($"Unrecognized database object '{name}'");
            }
        }
        foreach (var table in tables.Keys.ToArray())
        {
            var columns = new List<string>();
            using var command = Command(connection, transaction, $"PRAGMA main.table_xinfo({Quote(table)})", token);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt32(6) != 0) throw Unsupported($"Computed or hidden columns in '{table}'");
                columns.Add(reader.GetString(1));
            }
            if (!allowed[table].All(columns.Contains)) throw Unsupported($"Required columns are missing from '{table}'");
            tables[table] = columns.ToArray();
        }

        string[] required = (family, kind) switch
        {
            (BrowserFamily.Chromium, BrowserDataKind.Cookies) => ["meta", "cookies"],
            (BrowserFamily.Chromium, BrowserDataKind.History) => ["meta", "urls", "visits"],
            (BrowserFamily.Firefox, BrowserDataKind.Cookies) => ["moz_cookies"],
            _ => ["moz_places", "moz_historyvisits", "moz_bookmarks", "moz_keywords"]
        };
        if (required.Any(t => !tables.ContainsKey(t))) throw Unsupported("Required browser tables are missing");
        if (tables.ContainsKey("moz_origins") && !tables["moz_places"].Contains("origin_id"))
            throw Unsupported("The origins table has no matching place relationship");

        // Browser TEMP triggers do not exist in a fresh connection. Refuse every temporary
        // object: a reused connection could otherwise shadow an unqualified main table name.
        if (Scalar(connection, transaction, "SELECT COUNT(*) FROM temp.sqlite_schema", token) != 0)
            throw Unsupported("The connection contains temporary database objects");
        using (var command = Command(connection, transaction, "PRAGMA database_list", token))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                if (reader.GetString(1) is not ("main" or "temp")) throw Unsupported("The connection has an attached database");

        ValidateForeignKeys(connection, transaction, tables, family, kind, token);
        int version;
        if (family == BrowserFamily.Chromium)
        {
            version = MetaVersion("version");
            var compatible = MetaVersion("last_compatible_version");
            var min = kind == BrowserDataKind.Cookies ? 18 : 45;
            var max = kind == BrowserDataKind.Cookies ? 24 : 70;
            if (version < min || version > max || compatible < 1 || compatible > version || compatible > max)
                throw Unsupported($"Browser schema version {version} is outside the supported {min}–{max} range");
        }
        else
        {
            version = checked((int)Scalar(connection, transaction, "PRAGMA user_version", token));
            var min = kind == BrowserDataKind.Cookies ? 10 : 52;
            var max = kind == BrowserDataKind.Cookies ? 17 : 88;
            if (version < min || version > max)
                throw Unsupported($"Browser schema version {version} is outside the supported {min}–{max} range");
        }
        var fingerprint = Convert.ToHexString(HashQueries(connection, transaction,
            ["SELECT type,name,tbl_name,sql FROM main.sqlite_schema ORDER BY type,name"], token));
        return new(version, fingerprint, tables);

        int MetaVersion(string key)
        {
            using var command = Command(connection, transaction, "SELECT value FROM meta WHERE key = $key", token);
            command.Parameters.AddWithValue("$key", key);
            using var reader = command.ExecuteReader();
            if (!reader.Read() || !int.TryParse(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture), out var value) || reader.Read())
                throw Unsupported("Browser version metadata is missing or invalid");
            return value;
        }
    }

    private static void ValidateForeignKeys(SqliteConnection connection, SqliteTransaction? transaction,
        Dictionary<string, string[]> tables, BrowserFamily family, BrowserDataKind kind, CancellationToken token)
    {
        // Only relationships actually used by the Firefox schema are accepted. In particular,
        // never allow a visit or cookie deletion to cascade into bookmarks/settings/downloads.
        HashSet<string> allowed = family == BrowserFamily.Firefox && kind == BrowserDataKind.History
            ? ["moz_places|origin_id|moz_origins|id|NO ACTION", "moz_places_extra|place_id|moz_places|id|CASCADE",
               "moz_historyvisits_extra|visit_id|moz_historyvisits|id|CASCADE",
               "moz_places_metadata|place_id|moz_places|id|CASCADE",
               "moz_places_metadata|referrer_place_id|moz_places|id|CASCADE",
               "moz_places_metadata|search_query_id|moz_places_metadata_search_queries|id|CASCADE",
               "moz_newtab_shortcuts_interaction|place_id|moz_places|id|CASCADE"]
            : [];
        foreach (var table in tables.Keys)
        {
            using var command = Command(connection, transaction, $"PRAGMA main.foreign_key_list({Quote(table)})", token);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt32(1) != 0 || reader.IsDBNull(2) || reader.IsDBNull(3) || reader.IsDBNull(4))
                    throw Unsupported($"Unexpected foreign-key relationship in '{table}'");
                var target = reader.GetString(2);
                var key = $"{table}|{reader.GetString(3)}|{target}|{reader.GetString(4)}|{reader.GetString(6)}";
                if (!allowed.Contains(key) || reader.GetString(5) != "NO ACTION" || !tables.ContainsKey(target))
                    throw Unsupported($"Unexpected foreign-key relationship in '{table}'");
            }
        }
    }

    private static string CookieTable(BrowserFamily family) => family == BrowserFamily.Firefox ? "moz_cookies" : "cookies";
    private static string CookieHost(BrowserFamily family) => family == BrowserFamily.Firefox ? "host" : "host_key";
    private static void ConfigureKeep(SqliteConnection connection, IReadOnlyList<string>? domains)
    {
        var frozen = CookieKeepList.Normalize(domains);
        connection.CreateFunction<string?, bool>("ocs_keep_cookie", host => CookieKeepList.Matches(host, frozen), isDeterministic: true);
    }

    private static long CountRecords(SqliteConnection connection, SqliteTransaction? transaction,
        BrowserDataKind kind, BrowserFamily family, CancellationToken token)
    {
        var table = (family, kind) switch
        {
            (BrowserFamily.Chromium, BrowserDataKind.Cookies) => "cookies",
            (BrowserFamily.Chromium, BrowserDataKind.History) => "visits",
            (BrowserFamily.Firefox, BrowserDataKind.Cookies) => "moz_cookies",
            _ => "moz_historyvisits"
        };
        return Scalar(connection, transaction, $"SELECT COUNT(*) FROM {Quote(table)}" + (kind == BrowserDataKind.Cookies ? $" WHERE NOT ocs_keep_cookie({CookieHost(family)})" : ""), token);
    }

    private static byte[] HashQueries(SqliteConnection connection, SqliteTransaction? transaction,
        IReadOnlyList<string> queries, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var query in queries)
        {
            Append(Encoding.UTF8.GetBytes(query));
            using var command = Command(connection, transaction, query, token);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                hash.AppendData([0xFF]);
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    switch (reader.GetValue(i))
                    {
                        case DBNull: hash.AppendData([0]); break;
                        case long number:
                            hash.AppendData([1]);
                            var bytes = new byte[sizeof(long)];
                            BinaryPrimitives.WriteInt64LittleEndian(bytes, number);
                            Append(bytes);
                            break;
                        case double number:
                            hash.AppendData([2]);
                            var floatBytes = new byte[sizeof(long)];
                            BinaryPrimitives.WriteInt64LittleEndian(floatBytes, BitConverter.DoubleToInt64Bits(number));
                            Append(floatBytes);
                            break;
                        case string value: hash.AppendData([3]); Append(Encoding.UTF8.GetBytes(value)); break;
                        case byte[] value: hash.AppendData([4]); Append(value); break;
                        default: throw Unsupported("Unsupported SQLite value type");
                    }
                }
            }
            hash.AppendData([0xFE]);
        }
        return hash.GetHashAndReset();

        void Append(byte[] data)
        {
            Span<byte> length = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(length, data.LongLength);
            hash.AppendData(length);
            hash.AppendData(data);
        }
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = 5;
        return command;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken token)
    {
        using var command = Command(connection, transaction, sql, token);
        using var registration = token.Register(command.Cancel);
        command.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
    }

    private static long Scalar(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken token)
    {
        using var command = Command(connection, transaction, sql, token);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void DeleteOptional(SqliteConnection connection, SqliteTransaction transaction, Schema schema,
        string table, CancellationToken token)
    {
        if (schema.Tables.ContainsKey(table)) Execute(connection, transaction, $"DELETE FROM {Quote(table)}", token);
    }

    private static void AddIfColumn(Schema schema, string table, List<string> assignments, string column, string value)
    {
        if (schema.Tables[table].Contains(column)) assignments.Add($"{Quote(column)} = {value}");
    }

    private static string OrderColumns(Schema schema, string table, string prefix = "") =>
        string.Join(",", schema.Tables[table].Select(c => prefix + Quote(c)));
    private static bool IsInternalTable(string name) => name is "sqlite_sequence" or "sqlite_stat1" or "sqlite_stat2" or "sqlite_stat3" or "sqlite_stat4";
    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
    private static NotSupportedException Unsupported(string reason) =>
        new($"{reason}. This browser database was skipped; use the browser's own Clear browsing data command or update ForgeSweeper.");
    private sealed record Schema(int Version, string Fingerprint, Dictionary<string, string[]> Tables);
}
