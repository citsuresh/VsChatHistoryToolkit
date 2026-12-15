using Microsoft.Data.Sqlite;

namespace VsChatHistoryToolkit;

/// <summary>
/// Opens session-store.db. Read paths use mode=ro plus query_only (never immutable=1: it ignores the WAL).
/// Only <see cref="OpenReadWrite"/> can write, and it never creates the file.
/// </summary>
public static class StoreConnection
{
    public const int ExpectedSchemaVersion = 8;
    public const int LatestSupportedSchemaVersion = 10;
    private const string SupportedVersions = "8 and 10";

    /// <summary>Bounded schema metadata only; deliberately usable before a schema is supported. Never reads history rows.</summary>
    public static SchemaResult InspectSchema(StorePaths paths)
    {
        using var conn = Open(paths, SqliteOpenMode.ReadOnly, 3000);
        Exec(conn, "PRAGMA query_only=ON");
        var tables = new List<SchemaTable>();
        var truncated = false;
        foreach (var table in new[] { "schema_version", "sessions", "turns", "checkpoints", "session_files", "session_refs", "assistant_usage_events", "search_index" })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name, type, \"notnull\", pk FROM pragma_table_info($table) ORDER BY cid LIMIT 65";
            cmd.Parameters.AddWithValue("$table", table);
            using var r = cmd.ExecuteReader();
            var columns = new List<SchemaColumn>();
            while (r.Read())
            {
                if (columns.Count == 64) { truncated = true; break; }
                columns.Add(new SchemaColumn(r.GetString(0), r.GetString(1), r.GetInt64(2) != 0, r.GetInt64(3)));
            }
            tables.Add(new SchemaTable(table, columns));
        }
        long? version = null;
        if (tables[0].Columns.Any(c => c.Name == "version"))
        {
            // Only a single, integer schema marker is reportable; no arbitrary schema_version values are echoed.
            var value = Scalar(conn, "SELECT CASE WHEN COUNT(*)=1 AND MIN(typeof(version))='integer' THEN MAX(version) END FROM schema_version");
            if (value is long number) version = number;
        }
        return new SchemaResult(version, Convert.ToInt64(Scalar(conn, "PRAGMA user_version")), tables) { Truncated = truncated };
    }

    public static SqliteConnection OpenReadOnly(StorePaths paths, int busyTimeoutMs = 3000)
    {
        var conn = Open(paths, SqliteOpenMode.ReadOnly, busyTimeoutMs);
        try
        {
            Exec(conn, "PRAGMA query_only=ON");
            EnsureSchema(conn);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public static SqliteConnection OpenReadWrite(StorePaths paths, int busyTimeoutMs)
    {
        var conn = Open(paths, SqliteOpenMode.ReadWrite, busyTimeoutMs);
        try
        {
            EnsureSchema(conn);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static SqliteConnection Open(StorePaths paths, SqliteOpenMode mode, int busyTimeoutMs)
    {
        if (!File.Exists(paths.DbPath))
            throw new ToolkitException(ErrorKind.StoreUnavailable, $"session-store.db not found at '{paths.DbPath}'.");

        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DbPath,
            Mode = mode,
            Pooling = false,
            // Microsoft.Data.Sqlite retries busy databases for its own default (30 s) and ignores PRAGMA busy_timeout.
            DefaultTimeout = Math.Max(1, (int)Math.Ceiling(busyTimeoutMs / 1000.0)),
        }.ToString();

        var conn = new SqliteConnection(cs);
        try
        {
            conn.Open();
            Exec(conn, $"PRAGMA busy_timeout={busyTimeoutMs}");
            return conn;
        }
        catch (SqliteException ex)
        {
            conn.Dispose();
            throw new ToolkitException(ErrorKind.StoreUnavailable, $"Cannot open session-store.db ({mode}): {ex.Message}");
        }
    }

    /// <summary>
    /// The real store keeps its schema number in a one-row schema_version table and leaves PRAGMA user_version at 0.
    /// The table is authoritative; user_version is used only when the table does not exist.
    /// </summary>
    private static void EnsureSchema(SqliteConnection conn)
    {
        long? version;
        string source;
        try
        {
            if (Scalar(conn, "SELECT name FROM sqlite_master WHERE type = 'table' AND name = 'schema_version'") is not null)
            {
                source = "schema_version table";
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*), MAX(version), MIN(typeof(version)) FROM schema_version";
                using var reader = cmd.ExecuteReader();
                reader.Read();
                var rows = reader.GetInt64(0);
                if (rows != 1)
                    throw new ToolkitException(ErrorKind.SchemaMismatch,
                        $"The schema_version table of session-store.db has {rows} rows; exactly one integer version ({SupportedVersions}) is expected.");
                if (!reader.IsDBNull(1) && reader.GetString(2) != "integer")
                    throw new ToolkitException(ErrorKind.SchemaMismatch, "The schema_version marker must be an integer.");
                version = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
            else
            {
                version = Convert.ToInt64(Scalar(conn, "PRAGMA user_version"));
                source = "PRAGMA user_version";
            }
        }
        catch (SqliteException ex)
        {
            // BUSY, LOCKED, IOERR and CANTOPEN are transient access problems, not evidence of an unsupported schema.
            var transient = ex.SqliteErrorCode is 5 or 6 or 10 or 14;
            throw new ToolkitException(transient ? ErrorKind.StoreUnavailable : ErrorKind.SchemaMismatch,
                $"Cannot read the schema version of session-store.db (SQLite code {ex.SqliteErrorCode}).");
        }

        if (version is null)
            throw new ToolkitException(ErrorKind.SchemaMismatch,
                $"The version in the {source} of session-store.db is NULL; this toolkit supports versions {SupportedVersions} only.");
        if (version is not (ExpectedSchemaVersion or LatestSupportedSchemaVersion))
            throw new ToolkitException(ErrorKind.SchemaMismatch,
                $"Unsupported session-store.db schema version {version} (from the {source}); this toolkit supports versions {SupportedVersions} only.");
        if (version == LatestSupportedSchemaVersion) EnsureSchema10Shape(conn);
    }

    private static void EnsureSchema10Shape(SqliteConnection conn)
    {
        RequireColumns(conn, "sessions", "id:TEXT cwd:TEXT repository:TEXT host_type:TEXT branch:TEXT summary:TEXT created_at:TEXT updated_at:TEXT");
        RequireColumns(conn, "turns", "id:INTEGER session_id:TEXT turn_index:INTEGER user_message:TEXT assistant_response:TEXT timestamp:TEXT");
        RequireColumns(conn, "checkpoints", "session_id:TEXT checkpoint_number:INTEGER title:TEXT overview:TEXT history:TEXT work_done:TEXT technical_details:TEXT important_files:TEXT next_steps:TEXT created_at:TEXT");
        RequireColumns(conn, "search_index", "content: session_id: source_type: source_id:");
        if (TableExists(conn, "assistant_usage_events"))
            RequireColumns(conn, "assistant_usage_events", "id:INTEGER session_id:TEXT turn_index:INTEGER agent_id:TEXT parent_tool_call_id:TEXT model:TEXT input_tokens:INTEGER output_tokens:INTEGER cache_read_tokens:INTEGER cache_write_tokens:INTEGER reasoning_tokens:INTEGER total_nano_aiu:INTEGER request_multiplier:REAL duration_ms:INTEGER created_at:TEXT");
        if (TableExists(conn, "session_files"))
            RequireColumns(conn, "session_files", "id:INTEGER session_id:TEXT file_path:TEXT tool_name:TEXT turn_index:INTEGER first_seen_at:TEXT");
        try
        {
            // Compile, do not execute, a representative FTS5 query. An ordinary lookalike table is not compatible.
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN SELECT snippet(search_index, 0, '[', ']', '...', 32) FROM search_index WHERE search_index MATCH '0' ORDER BY rank LIMIT 1";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) { }
        }
        catch (SqliteException)
        {
            throw new ToolkitException(ErrorKind.SchemaMismatch, "Schema 10 search_index is not a compatible FTS5 table.");
        }
    }

    private static bool TableExists(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table";
        cmd.Parameters.AddWithValue("$table", table);
        return cmd.ExecuteScalar() is not null;
    }

    private static void RequireColumns(SqliteConnection conn, string table, string specification)
    {
        if (!TableExists(conn, table))
            throw new ToolkitException(ErrorKind.SchemaMismatch, $"Schema 10 requires table {table}.");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name, type FROM pragma_table_info($table)";
        cmd.Parameters.AddWithValue("$table", table);
        var columns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (var r = cmd.ExecuteReader())
            while (r.Read()) columns.Add(r.GetString(0), r.GetString(1));
        foreach (var column in specification.Split(' '))
        {
            var pair = column.Split(':');
            if (!columns.TryGetValue(pair[0], out var type) || !type.Equals(pair[1], StringComparison.OrdinalIgnoreCase))
                throw new ToolkitException(ErrorKind.SchemaMismatch, $"Schema 10 requires {table}.{pair[0]} with declared type '{pair[1]}'.");
        }
    }

    private static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = cmd.ExecuteScalar();
        return value is DBNull ? null : value;
    }
}
