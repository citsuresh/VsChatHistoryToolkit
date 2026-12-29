using System.Globalization;
using Microsoft.Data.Sqlite;

namespace VsChatHistoryToolkit;

/// <summary>
/// Usage and file commands run one set of queries over session-store.db plus what the session logs add to it. When the
/// logs can add something the database is copied into memory and completed there; the store itself is never written.
/// </summary>
public sealed partial class ChatStore
{
    private sealed class Merged : IDisposable
    {
        public required SqliteConnection Conn { get; init; }
        public bool FromLogs { get; set; }
        /// <summary>Whether the last chat merged has a database row.</summary>
        public bool HadRow { get; set; }
        public bool FilesFromLogs { get; set; }
        public int Unread { get; set; }
        public string? Warning { get; set; }
        public void Dispose() => Conn.Dispose();

        public T Stamp<T>(T result) where T : ToolResult
        {
            var warnings = new List<string>();
            if (Warning is not null) warnings.Add(Warning);
            if (Unread > 0) warnings.Add($"{Unread} chat log(s) were not read completely; their figures may be low or missing.");
            return (T)((ToolResult)result with
            {
                Truncated = result.Truncated || Unread > 0,
                Coverage = FromLogs ? Caps.FolderCoverage : Caps.Coverage,
                Warning = warnings.Count == 0 ? result.Warning : string.Join(" ", warnings),
            });
        }
    }

    private const string FilesFromLogsNote =
        "Includes files from session logs: edit tools only, so changes made by shell commands are not listed.";

    private const string ExtraNote =
        "Totals include context compaction and usage the log does not tie to a request (see compaction and unattributed); "
        + "groupings, turns and days hold request records only, and credits cover request records only.";

    private const string DatedExtraNote =
        "With --from or --to, totals include context compaction in that range (see compaction) but not unattributed usage, "
        + "which has no date; groupings, turns and days hold request records only, and credits cover request records only.";

    /// <param name="onlyId">Reads one chat's log only; null reads every log.</param>
    private Merged OpenMerged(string? onlyId = null)
    {
        var elapsed = StartTimer();
        var budget = TimeSpan.FromSeconds(Caps.FolderScanMaxSeconds);
        var listed = true;
        var folders = onlyId is null
            ? FolderChats(out listed)
            : SessionCatalog.Get(_paths, onlyId) is { } one ? new List<FolderChat> { one } : new List<FolderChat>();
        var real = TryOpen(folders.Count > 0, out var warning);
        warning ??= listed ? null : "session-state could not be listed; chats that exist only there are missing.";
        // Without a session folder there is nothing to merge, and the store is queried as it is.
        if (real is not null && folders.Count == 0) return new Merged { Conn = real, Warning = warning };

        var dbTurns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows(real)) dbTurns[row.Id] = row.Turns;
        // A named folder without a log still has to exist for a command on that one chat.
        var logs = folders.Where(f => f.HasLog || (onlyId is not null && !dbTurns.ContainsKey(f.Id)))
            .OrderByDescending(f => f.Activity, StringComparer.Ordinal).ToList();
        if (real is not null && logs.Count == 0) return new Merged { Conn = real, Warning = warning };

        var mem = new SqliteConnection("Data Source=:memory:;Pooling=False");
        mem.Open();
        var merged = new Merged { Conn = mem, Warning = warning };
        try
        {
            using (real)
                real?.BackupDatabase(mem);
            using var tx = mem.BeginTransaction();
            PrepareTables(mem, tx);
            foreach (var chat in logs)
            {
                if (elapsed() >= budget) { merged.Unread++; continue; }
                var data = chat.HasLog ? UsageLog.Read(_paths.EventsPath(chat.Id), () => elapsed() >= budget) : new UsageLogData();
                if (!data.Complete) merged.Unread++;
                AddChat(mem, tx, merged, chat, data, dbTurns);
            }
            tx.Commit();
            return merged;
        }
        catch
        {
            merged.Dispose();
            throw;
        }
    }

    private static void Run(SqliteConnection conn, SqliteTransaction? tx, string sql, params object?[] values)
    {
        using var cmd = Command(conn, tx, sql, values);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Parameters are named $0, $1, ... in the order of <paramref name="values"/>.</summary>
    private static SqliteCommand Command(SqliteConnection conn, SqliteTransaction? tx, string sql, params object?[] values)
    {
        var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        for (var i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue("$" + i.ToString(CultureInfo.InvariantCulture), values[i] ?? DBNull.Value);
        return cmd;
    }

    private static bool TableThere(SqliteConnection conn, SqliteTransaction? tx, string table)
    {
        using var cmd = Command(conn, tx, "SELECT COUNT(*) FROM sqlite_master WHERE name = $0", table);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0;
    }

    private static HashSet<string> ColumnsOf(SqliteConnection conn, SqliteTransaction? tx, string table)
    {
        using var cmd = Command(conn, tx, $"SELECT name FROM pragma_table_info('{table}')");
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader();
        while (r.Read()) have.Add(r.GetString(0));
        return have;
    }

    private static void PrepareTables(SqliteConnection mem, SqliteTransaction tx)
    {
        Run(mem, tx, "CREATE TABLE IF NOT EXISTS sessions(id TEXT PRIMARY KEY, cwd TEXT, repository TEXT, host_type TEXT, branch TEXT, summary TEXT, created_at TEXT, updated_at TEXT)");
        Run(mem, tx, "CREATE TABLE IF NOT EXISTS turns(id INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT, turn_index INTEGER, user_message TEXT, assistant_response TEXT, timestamp TEXT, UNIQUE(session_id, turn_index))");
        Run(mem, tx, "CREATE TABLE usage_extra(session_id TEXT, kind TEXT, model TEXT, requests INTEGER, input_tokens INTEGER, output_tokens INTEGER, cache_read_tokens INTEGER, cache_write_tokens INTEGER, reasoning_tokens INTEGER, total_nano_aiu INTEGER, created_at TEXT)");
        if (TableThere(mem, tx, "assistant_usage_events"))
        {
            // Rebuilt without NOT NULL constraints: a log request before the first user message has no turn.
            Run(mem, tx, "CREATE TABLE usage_copy AS SELECT * FROM assistant_usage_events ORDER BY rowid");
            Run(mem, tx, "DROP TABLE assistant_usage_events");
            Run(mem, tx, "ALTER TABLE usage_copy RENAME TO assistant_usage_events");
        }
    }

    private static void AddChat(SqliteConnection mem, SqliteTransaction tx, Merged merged, FolderChat chat, UsageLogData data,
        Dictionary<string, int> dbTurns)
    {
        var id = chat.Id;
        var hasRow = dbTurns.TryGetValue(id, out var stored);
        merged.HadRow = hasRow;
        if (!hasRow)
        {
            var first = data.Turns.Count > 0 ? data.Turns[0].Text : null;
            var summary = string.IsNullOrWhiteSpace(first) ? null : TextUtil.Cap(TextUtil.Collapse(first), Caps.TitleChars, out _);
            Run(mem, tx, "INSERT INTO sessions(id, cwd, repository, host_type, branch, summary, created_at, updated_at) VALUES($0,$1,$2,$3,$4,$5,$6,$7)",
                id, chat.Cwd, chat.Repository, chat.HostType, chat.Branch, summary,
                chat.Created ?? (data.Turns.Count > 0 ? data.Turns[0].At : null), chat.Activity);
            merged.FromLogs = true;
        }

        foreach (var (index, at, _) in data.Turns.Where(t => t.Index >= stored))
        {
            Run(mem, tx, "INSERT OR IGNORE INTO turns(session_id, turn_index, timestamp) VALUES($0,$1,$2)", id, index, at);
            merged.FromLogs = true;
        }

        AddFiles(mem, tx, merged, id, data);
        AddUsage(mem, tx, merged, id, data);
    }

    private static void AddFiles(SqliteConnection mem, SqliteTransaction tx, Merged merged, string id, UsageLogData data)
    {
        if (data.Files.Count == 0) return;
        if (!TableThere(mem, tx, "session_files"))
            Run(mem, tx, "CREATE TABLE session_files(id INTEGER PRIMARY KEY AUTOINCREMENT, session_id TEXT, file_path TEXT, tool_name TEXT, turn_index INTEGER, first_seen_at TEXT)");
        if (!FilesColumns.All(ColumnsOf(mem, tx, "session_files").Contains)) return;

        var known = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = Command(mem, tx, "SELECT file_path FROM session_files WHERE session_id = $0", id))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (Str(r, 0) is { } p) known.Add(p);
        foreach (var file in data.Files)
        {
            if (!known.Add(file.Path)) continue;
            Run(mem, tx, "INSERT INTO session_files(session_id, file_path, tool_name, turn_index, first_seen_at) VALUES($0,$1,$2,$3,$4)",
                id, file.Path, file.Tool, file.TurnIndex, file.At);
            merged.FromLogs = merged.FilesFromLogs = true;
        }
    }

    private static readonly (string Name, string Type)[] CategoryColumns =
    {
        ("reasoning_effort", "TEXT"), ("initiator", "TEXT"), ("finish_reason", "TEXT"), ("content_filter_triggered", "INTEGER"),
    };

    private static void AddUsage(SqliteConnection mem, SqliteTransaction tx, Merged merged, string id, UsageLogData data)
    {
        if (data.Requests.Count == 0 && data.Compactions.Count == 0 && data.Gap.Count == 0 && data.GapNanoAiu == 0) return;
        if (!TableThere(mem, tx, "assistant_usage_events"))
            Run(mem, tx, "CREATE TABLE assistant_usage_events(id INTEGER, session_id TEXT, turn_index INTEGER, agent_id TEXT, model TEXT, input_tokens INTEGER, output_tokens INTEGER, cache_read_tokens INTEGER, cache_write_tokens INTEGER, reasoning_tokens INTEGER, total_nano_aiu INTEGER, request_multiplier REAL, duration_ms INTEGER, created_at TEXT)");
        var columns = ColumnsOf(mem, tx, "assistant_usage_events");
        // A table this tool does not understand is reported as before, not half filled.
        if (!UsageColumns.All(columns.Contains)) return;

        // Database rows of this chat that no log record has claimed yet. Each can be claimed once, so identical requests stay apart.
        var unclaimed = new Dictionary<(string, long, long, long), List<Counters>>();
        var rows = 0;
        using (var cmd = Command(mem, tx, "SELECT model, input_tokens, output_tokens, total_nano_aiu, cache_read_tokens, cache_write_tokens, reasoning_tokens FROM assistant_usage_events WHERE session_id = $0", id))
        using (var r = cmd.ExecuteReader())
        {
            long N(int i) => r.IsDBNull(i) ? 0 : r.GetInt64(i);
            while (r.Read())
            {
                var key = (Str(r, 0) ?? "", N(1), N(2), N(3));
                if (!unclaimed.TryGetValue(key, out var list)) unclaimed[key] = list = new List<Counters>();
                list.Add(new Counters(1, N(1), N(2), N(4), N(5), N(6), N(3)));
                rows++;
            }
        }

        // A log without request records adds only its totals, and only for a chat the database knows nothing about.
        if (data.Requests.Count == 0 && rows > 0) return;

        bool Claim(LogRequest q)
        {
            var key = (q.Model, q.Use.Input, q.Use.Output, q.Use.NanoAiu);
            if (!unclaimed.TryGetValue(key, out var list) || list.Count == 0) return false;
            list.RemoveAt(list.Count - 1);
            return true;
        }

        // Categories newer than the required columns: added to the copy when the store's table does not have them.
        foreach (var (name, type) in CategoryColumns)
            if (data.Requests.Count > 0 && !columns.Contains(name))
                Run(mem, tx, $"ALTER TABLE assistant_usage_events ADD COLUMN {name} {type}");

        var multiplier = columns.Contains("request_multiplier");
        foreach (var q in data.Requests)
        {
            if (Claim(q)) continue;
            var values = new List<object?>
            {
                id, q.TurnIndex, q.AgentId, q.Model, q.Use.Input, q.Use.Output, q.Use.CacheRead, q.Use.CacheWrite,
                q.Use.Reasoning, q.Use.NanoAiu, q.DurationMs, q.At, q.Effort, q.Initiator, q.FinishReason, q.ContentFiltered,
            };
            if (multiplier) values.Add(q.Cost);
            Run(mem, tx, "INSERT INTO assistant_usage_events(session_id, turn_index, agent_id, model, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, reasoning_tokens, total_nano_aiu, duration_ms, created_at, "
                + string.Join(", ", CategoryColumns.Select(c => c.Name)) + (multiplier ? ", request_multiplier" : "")
                + ") VALUES(" + string.Join(",", Enumerable.Range(0, values.Count).Select(i => "$" + i.ToString(CultureInfo.InvariantCulture))) + ")",
                values.ToArray());
            merged.FromLogs = true;
        }

        void Extra(string kind, string model, Counters c, string? at)
        {
            Run(mem, tx, "INSERT INTO usage_extra VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10)", id, kind, model.Length == 0 ? "unknown" : model,
                c.Requests, c.Input, c.Output, c.CacheRead, c.CacheWrite, c.Reasoning, c.NanoAiu, at);
            merged.FromLogs = true;
        }

        foreach (var q in data.Compactions)
            if (!Claim(q)) Extra("compaction", q.Model, q.Use, q.At);

        // Database rows the log does not hold already cover part of what the log totals leave unexplained.
        var databaseOnly = new Dictionary<string, Counters>(StringComparer.Ordinal);
        foreach (var (key, list) in unclaimed)
            foreach (var c in list)
                databaseOnly[key.Item1] = databaseOnly.GetValueOrDefault(key.Item1) + c;

        var nanoLeft = Math.Max(0, data.GapNanoAiu - databaseOnly.Values.Sum(c => c.NanoAiu));
        foreach (var (model, gap) in data.Gap)
        {
            var left = gap - databaseOnly.GetValueOrDefault(model);
            if (left.IsZero) continue;
            Extra("unattributed", model, left, null);
            nanoLeft -= left.NanoAiu;
        }
        if (nanoLeft > 0) Extra("unattributed", "unknown", new Counters(0, 0, 0, 0, 0, 0, nanoLeft), null);
    }

    /// <summary>
    /// Sums the compaction or unattributed figures. Date bounds apply to compactions only: unattributed usage has no date.
    /// Null when there is none.
    /// </summary>
    private static UsageExtra? ReadExtra(SqliteConnection conn, string kind, string? sessionId = null, string? from = null,
        string? to = null, string? repo = null, string? model = null)
    {
        if (!TableThere(conn, null, "usage_extra")) return null;
        var dated = kind == "compaction";
        using var cmd = Command(conn, null, """
            SELECT COALESCE(SUM(e.requests), 0), COALESCE(SUM(e.input_tokens), 0), COALESCE(SUM(e.output_tokens), 0),
                   COALESCE(SUM(e.cache_read_tokens), 0), COALESCE(SUM(e.cache_write_tokens), 0), COALESCE(SUM(e.reasoning_tokens), 0),
                   COALESCE(SUM(e.total_nano_aiu), 0), GROUP_CONCAT(DISTINCT e.model), COUNT(DISTINCT e.session_id)
            FROM usage_extra e LEFT JOIN sessions s ON s.id = e.session_id
            WHERE e.kind = $0 AND ($1 IS NULL OR e.session_id = $1)
              AND ($2 IS NULL OR e.created_at >= $2) AND ($3 IS NULL OR e.created_at < $3)
              AND ($4 IS NULL OR s.repository LIKE $4 ESCAPE '\')
              AND ($5 IS NULL OR instr(lower(e.model), lower($5)) > 0)
            """, kind, sessionId, dated ? from : null, dated ? to : null, Contains(repo) is string like ? like : null,
            string.IsNullOrWhiteSpace(model) ? null : model.Trim());
        using var r = cmd.ExecuteReader();
        r.Read();
        var chats = r.GetInt64(8);
        if (chats == 0) return null;
        var models = (Str(r, 7) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)
            .Take(Caps.StatsTop).Select(m => TextUtil.Cap(m, Caps.TitleChars, out _)).ToList();
        return new UsageExtra(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5),
            r.GetInt64(6), models, chats);
    }

    /// <summary>Adds the extra figures to a total of request records; credits stay those of the records.</summary>
    private static UsageTotals Include(UsageTotals t, params UsageExtra?[] extras)
    {
        foreach (var e in extras)
        {
            if (e is null) continue;
            t = t with
            {
                Requests = t.Requests + e.Requests,
                InputTokens = t.InputTokens + e.InputTokens,
                OutputTokens = t.OutputTokens + e.OutputTokens,
                CacheReadTokens = t.CacheReadTokens + e.CacheReadTokens,
                CacheWriteTokens = t.CacheWriteTokens + e.CacheWriteTokens,
                ReasoningTokens = t.ReasoningTokens + e.ReasoningTokens,
                NanoAiu = t.NanoAiu + e.NanoAiu,
            };
        }
        return t;
    }

    /// <summary>Chats that have extra figures but no request rows at all.</summary>
    private static int ExtraOnlyChats(SqliteConnection conn)
    {
        if (!TableThere(conn, null, "usage_extra")) return 0;
        var exclude = TableThere(conn, null, "assistant_usage_events")
            ? " WHERE session_id NOT IN (SELECT session_id FROM assistant_usage_events)"
            : "";
        return ScalarInt(conn, "SELECT COUNT(DISTINCT session_id) FROM usage_extra" + exclude, null);
    }

    private static string? Notes(params string?[] notes)
    {
        var text = string.Join(" ", notes.Where(n => !string.IsNullOrEmpty(n)).Select(n => n!.Trim()));
        return text.Length == 0 ? null : text;
    }
}
