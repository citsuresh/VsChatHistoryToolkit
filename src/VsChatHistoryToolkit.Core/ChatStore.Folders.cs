using Microsoft.Data.Sqlite;

namespace VsChatHistoryToolkit;

/// <summary>
/// Commands that merge session-store.db with the session-state folders. The database is optional and may be incomplete:
/// a chat is read from its log when the database has no row for it, or fewer turns than the log.
/// </summary>
public sealed partial class ChatStore
{
    private sealed record DbRow(string Id, string? Summary, string? Repository, string? Cwd, string? Branch, string? Created, string? LastTurn, int Turns);

    private List<FolderChat> FolderChats(out bool listed) => SessionCatalog.List(_paths, ListDirectories, out listed);

    /// <summary>
    /// Opens the database when it can be used. When it cannot and there are no chat folders to fall back on, the
    /// database error is thrown, as before.
    /// </summary>
    private SqliteConnection? TryOpen(bool hasFolderData, out string? warning)
    {
        warning = null;
        try { return Open(); }
        catch (ToolkitException ex) when (hasFolderData && ex.Kind is ErrorKind.StoreUnavailable or ErrorKind.SchemaMismatch)
        {
            warning = $"session-store.db was not read ({ex.Code}); only session-state folders were used.";
            return null;
        }
    }

    private static List<DbRow> Rows(SqliteConnection? conn, SessionQuery? q = null)
    {
        var rows = new List<DbRow>();
        if (conn is null) return rows;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH t AS (
                SELECT session_id, MAX(timestamp) AS last_ts, COUNT(*) AS n FROM turns GROUP BY session_id
            )
            SELECT s.id, s.summary, s.repository, s.cwd, s.branch, s.created_at, t.last_ts, COALESCE(t.n, 0)
            FROM sessions s LEFT JOIN t ON t.session_id = s.id
            WHERE ($repo IS NULL OR s.repository LIKE $repo ESCAPE '\')
              AND ($cwd IS NULL OR s.cwd LIKE $cwd ESCAPE '\')
              AND ($branch IS NULL OR s.branch LIKE $branch ESCAPE '\')
            """;
        cmd.Parameters.AddWithValue("$repo", Contains(q?.Repo));
        cmd.Parameters.AddWithValue("$cwd", Contains(q?.Cwd));
        cmd.Parameters.AddWithValue("$branch", Contains(q?.Branch));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add(new DbRow(r.GetString(0), Str(r, 1), Str(r, 2), Str(r, 3), Str(r, 4), Str(r, 5), Str(r, 6), r.GetInt32(7)));
        return rows;
    }

    private static bool LogMayBeNewer(DbRow row, FolderChat chat)
    {
        if (!chat.HasLog) return false;
        var last = SessionCatalog.Normalize(row.LastTurn ?? row.Created);
        return last is null || string.CompareOrdinal(chat.Activity, last) > 0;
    }

    private static bool Matches(string? value, string? filter) =>
        string.IsNullOrWhiteSpace(filter) || (value?.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) ?? false);

    public SessionsResult Sessions(SessionQuery q) => Sessions(q, titles: true, out _);

    /// <param name="titles">False when only the choice of chats is needed.</param>
    /// <param name="more">More chats match than the limit allows.</param>
    private SessionsResult Sessions(SessionQuery q, bool titles, out bool more)
    {
        var take = Caps.ClampLimit(q.Limit, out var clamped);
        var from = NormalizeBound(q.From, "--from", endOfDay: false);
        var to = NormalizeBound(q.To, "--to", endOfDay: true);
        var elapsed = StartTimer();
        var budget = TimeSpan.FromSeconds(Caps.FolderScanMaxSeconds);

        var folders = FolderChats(out var listed);
        using var conn = TryOpen(folders.Count > 0, out var warning);
        var rows = Rows(conn, q);
        var allIds = Rows(conn).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byId = folders.ToDictionary(f => f.Id, StringComparer.OrdinalIgnoreCase);

        // Estimate is never earlier than the chat's true end, so candidates can be read newest first and cut off early.
        var candidates = new List<(string Estimate, DbRow? Row, FolderChat? Chat, bool Scan)>();
        foreach (var row in rows)
        {
            byId.TryGetValue(row.Id, out var chat);
            var newer = chat is not null && LogMayBeNewer(row, chat);
            candidates.Add((newer ? chat!.Activity : row.LastTurn ?? row.Created ?? "", row, chat, newer));
        }
        foreach (var chat in folders)
            if (!allIds.Contains(chat.Id) && Matches(chat.Repository, q.Repo) && Matches(chat.Cwd, q.Cwd) && Matches(chat.Branch, q.Branch))
                candidates.Add((chat.Activity, null, chat, chat.HasLog));

        var truncated = clamped || !listed;
        var folderData = false;
        var list = new List<SessionSummary>();
        foreach (var (estimate, row, chat, needsScan) in candidates.OrderByDescending(c => c.Estimate, StringComparer.Ordinal))
        {
            if (from is not null && string.CompareOrdinal(estimate, from) < 0) break;
            if (list.Count > take && string.CompareOrdinal(estimate, list.Select(SortKey).OrderByDescending(x => x, StringComparer.Ordinal).ElementAt(take)) < 0) break;

            LogScan? scan = null;
            if (needsScan)
            {
                if (elapsed() < budget) scan = SessionLog.Read(_paths.EventsPath(chat!.Id), outOfTime: () => elapsed() >= budget);
                truncated |= scan is null || !scan.Complete;
            }
            var fromLog = scan is not null && (row is null || scan.TurnCount > row.Turns);

            var start = row is null ? chat!.Created : row.Created;
            var end = fromLog ? scan!.LastTimestamp : row?.LastTurn;
            var key = end ?? start ?? "";
            if (from is not null && string.CompareOrdinal(key, from) < 0) continue;
            if (to is not null && string.CompareOrdinal(key, to) >= 0) continue;

            var id = row?.Id ?? chat!.Id;
            var (title, titleSource, cut) = titles ? ResolveTitle(id, row?.Summary) : default;
            if (titles && title is null && scan?.FirstUser is { } first && !string.IsNullOrWhiteSpace(first))
            {
                title = TextUtil.Cap(TextUtil.Collapse(first), Caps.TitleChars, out cut);
                titleSource = "first_message";
            }
            truncated |= cut;
            folderData |= row is null || fromLog;
            list.Add(new SessionSummary(id, title, titleSource,
                row is null ? chat!.Repository : row.Repository, row is null ? chat!.Cwd : row.Cwd, row is null ? chat!.Branch : row.Branch,
                start, end, fromLog ? scan!.TurnCount : row?.Turns ?? 0)
            { Source = SourceOf(row is not null, chat) });
        }

        var page = list.OrderByDescending(SortKey, StringComparer.Ordinal).Take(take).ToList();
        more = list.Count > take;
        truncated |= more;
        return new SessionsResult(take, page)
        {
            Truncated = truncated,
            Coverage = folderData ? Caps.FolderCoverage : Caps.Coverage,
            Warning = warning ?? (listed ? null : "session-state could not be listed; chats that exist only there are missing."),
        };

        static string SortKey(SessionSummary s) => s.End ?? s.Start ?? "";
    }

    private static string SourceOf(bool hasRow, FolderChat? chat) =>
        !hasRow ? "folder" : chat is { HasLog: true } ? "both" : "db";

    public ShowResult Show(string id)
    {
        StorePaths.ValidateSessionId(id);
        var chat = SessionCatalog.Get(_paths, id);
        using var conn = TryOpen(chat is not null, out var warning);
        var row = Rows(conn).FirstOrDefault(r => r.Id == id);
        if (row is null && chat is null) throw NotFound(id);

        var scan = chat is { HasLog: true } && (row is null || LogMayBeNewer(row, chat)) ? SessionLog.Read(_paths.EventsPath(id)) : null;
        var fromLog = scan is not null && (row is null || scan.TurnCount > row.Turns);
        var files = chat is null ? new List<CheckpointFile>() : CheckpointFiles.List(_paths, id);

        ShowResult result;
        if (row is not null)
        {
            result = ShowDb(conn!, id);
            if (fromLog)
                result = result with { Session = result.Session with { End = scan!.LastTimestamp, TurnCount = scan.TurnCount } };
        }
        else
        {
            var (title, titleSource, cut) = ResolveTitle(id, null);
            if (title is null && !string.IsNullOrWhiteSpace(scan?.FirstUser))
            {
                title = TextUtil.Cap(TextUtil.Collapse(scan.FirstUser), Caps.TitleChars, out cut);
                titleSource = "first_message";
            }
            var solution = SolutionFinder.Scan(_paths.EventsPath(id));
            result = new ShowResult(
                new SessionSummary(id, title, titleSource, chat!.Repository, chat.Cwd, chat.Branch, chat.Created,
                    scan?.LastTimestamp, scan?.TurnCount ?? 0),
                chat.HostType, null, chat.UserNamed, solution.Solution ?? "unknown",
                solution.Solution is not null ? "events.jsonl" : solution.Incomplete ? "incomplete" : "none",
                chat.HasYaml, Array.Empty<CheckpointTitle>())
            { Truncated = cut || solution.Incomplete || solution.SolutionCut };
        }

        var truncated = result.Truncated || scan is { Complete: false };
        var checkpointsFromFiles = files.Count > result.Checkpoints.Count && result.Checkpoints.Count < Caps.MaxCheckpoints;
        if (checkpointsFromFiles)
        {
            var titles = new List<CheckpointTitle>();
            foreach (var file in files.Take(Caps.MaxCheckpoints))
            {
                titles.Add(new CheckpointTitle(file.Number, TextUtil.Cap(TextUtil.Collapse(file.Title), Caps.TitleChars, out var cut)));
                truncated |= cut;
            }
            truncated |= files.Count > Caps.MaxCheckpoints;
            result = result with { Checkpoints = titles };
        }

        return result with
        {
            Session = result.Session with { Source = SourceOf(row is not null, chat) },
            Truncated = truncated,
            Coverage = row is null || fromLog || checkpointsFromFiles ? Caps.FolderCoverage : Caps.Coverage,
            Warning = warning ?? (scan is { Recognised: false } ? UnrecognisedLog : null),
        };
    }

    private const string UnrecognisedLog = "events.jsonl has a format this tool does not recognise; turns may be missing.";

    public TurnsResult Turns(string id, int? index, (int From, int To)? range, int? maxChars)
    {
        StorePaths.ValidateSessionId(id);
        var (a, b, perField, clamped) = TurnWindow(index, range, maxChars);
        var chat = SessionCatalog.Get(_paths, id);
        using var conn = TryOpen(chat is not null, out var warning);
        var row = Rows(conn).FirstOrDefault(r => r.Id == id);
        if (row is null && chat is null) throw NotFound(id);

        LogScan? scan = null;
        var wanted = new List<LogTurn>();
        if (chat is { HasLog: true } && (row is null || LogMayBeNewer(row, chat)))
            scan = SessionLog.Read(_paths.EventsPath(id), onTurn: t => { if (t.Index >= a && t.Index <= b) wanted.Add(t); });

        if (row is not null && (scan is null || scan.TurnCount <= row.Turns))
            return TurnsDb(conn!, id, a, b, perField, clamped) with { Source = SourceOf(true, chat) };

        var truncated = clamped || scan is { Complete: false };
        var budget = new CharBudget(Caps.TurnsBudgetChars);
        var items = new List<TurnItem>();
        foreach (var t in wanted)
        {
            var cut = false;
            var user = budget.Take(t.User, perField, ref cut);
            var reply = budget.Take(t.Reply, perField, ref cut);
            truncated |= cut;
            items.Add(new TurnItem(t.Index, t.Timestamp, user, reply, t.User?.Length ?? 0, t.Reply?.Length ?? 0, cut));
        }

        return new TurnsResult(id, scan?.TurnCount ?? 0, items)
        {
            Truncated = truncated,
            Source = SourceOf(row is not null, chat),
            Coverage = Caps.FolderCoverage,
            Warning = warning ?? (scan is { Recognised: false } ? UnrecognisedLog : null),
        };
    }

    public CheckpointsResult Checkpoints(string id, bool full)
    {
        StorePaths.ValidateSessionId(id);
        var chat = SessionCatalog.Get(_paths, id);
        using var conn = TryOpen(chat is not null, out var warning);
        var hasRow = Rows(conn).Any(r => r.Id == id);
        if (!hasRow && chat is null) throw NotFound(id);

        var files = chat is null ? new List<CheckpointFile>() : CheckpointFiles.List(_paths, id);
        if (hasRow && files.Count <= ScalarInt(conn!, "SELECT COUNT(*) FROM checkpoints WHERE session_id = $id", id))
            return CheckpointsDb(conn!, id, full) with { Source = SourceOf(true, chat) };

        var budget = new CharBudget(Caps.CheckpointsBudgetChars);
        var truncated = files.Count > Caps.MaxCheckpoints;
        var items = new List<CheckpointItem>();
        foreach (var file in files.Take(Caps.MaxCheckpoints))
        {
            var text = CheckpointFiles.Read(file.Path);
            truncated |= text is null;
            var title = budget.Take(TextUtil.Collapse(file.Title), Caps.TitleChars, ref truncated);
            var overview = budget.Take(CheckpointFiles.Section(text, "overview"),
                full ? Caps.CheckpointFieldChars : Caps.CheckpointOverviewChars, ref truncated);
            string? Field(string tag) => full
                ? budget.Take(CheckpointFiles.Section(text, tag), Caps.CheckpointFieldChars, ref truncated)
                : null;
            items.Add(new CheckpointItem(file.Number, title, overview, null, Field("history"), Field("work_done"),
                Field("technical_details"), Field("important_files"), Field("next_steps")));
        }

        return new CheckpointsResult(id, full, items)
        {
            Truncated = truncated,
            Source = SourceOf(hasRow, chat),
            Coverage = items.Count > 0 || !hasRow ? Caps.FolderCoverage : Caps.Coverage,
            Warning = warning,
        };
    }

    public EventsResult Events(string id)
    {
        StorePaths.ValidateSessionId(id);
        var chat = SessionCatalog.Get(_paths, id);
        using var conn = TryOpen(chat is not null, out var warning);
        var hasRow = Rows(conn).Any(r => r.Id == id);
        if (!hasRow && chat is null) throw NotFound(id);
        return EventsSummaryScanner.Scan(id, _paths.EventsPath(id)) with
        {
            Source = SourceOf(hasRow, chat),
            Coverage = hasRow ? Caps.Coverage : Caps.FolderCoverage,
            Warning = warning,
        };
    }

    /// <summary>
    /// Database hits (full-text index) plus a scan of what the index cannot contain: chats without a row and turns after
    /// the stored ones, newest chat first. The two lists are interleaved so neither can crowd out the other.
    /// </summary>
    public SearchResult Search(string terms, int? limit)
    {
        var take = Caps.ClampLimit(limit, out var clamped);
        var tokens = FtsQuery.Tokenize(terms ?? "", out var tokensCut);
        if (tokens.Count == 0)
            throw new ToolkitException(ErrorKind.Usage, "Search needs at least one word or number to look for.");
        var elapsed = StartTimer();
        var budget = TimeSpan.FromSeconds(Caps.FolderScanMaxSeconds);

        var folders = FolderChats(out var listed);
        using var conn = TryOpen(folders.Count > 0, out var warning);
        var rows = Rows(conn).ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        var truncated = clamped || tokensCut || !listed;

        var dbHits = new List<SearchHit>();
        if (conn is not null)
            foreach (var (snippet, sessionId, sourceType, sourceId) in QuerySnippets(conn, FtsQuery.ToMatch(tokens), take + 1))
            {
                var text = TextUtil.Cap(TextUtil.Collapse(snippet), Caps.SnippetChars, out var cut);
                truncated |= cut;
                dbHits.Add(new SearchHit(string.IsNullOrEmpty(sessionId) ? null : sessionId, sourceType, sourceId, text));
            }

        var folderHits = new List<SearchHit>();
        var skipped = 0;
        var stored = StoredCheckpoints(conn);
        foreach (var chat in folders.OrderByDescending(c => c.Activity, StringComparer.Ordinal))
        {
            rows.TryGetValue(chat.Id, out var row);
            var scanLog = chat.HasLog && (row is null || LogMayBeNewer(row, chat));
            // The index covers the stored checkpoints only, so later checkpoint files are searched here.
            var files = CheckpointFiles.List(_paths, chat.Id);
            if (row is not null) files.RemoveAll(f => stored.Contains((row.Id, f.Number)));
            if (!scanLog && files.Count == 0) continue;
            if (folderHits.Count > take || elapsed() >= budget) { skipped++; continue; }

            var found = new List<SearchHit>();
            void Consider(string sourceType, string sourceId, int? turn, string text)
            {
                if (Snippet(text, tokens) is not { } snippet) return;
                // The newest matches of a chat are kept.
                if (found.Count == Caps.FolderHitsPerChat) { found.RemoveAt(0); truncated = true; }
                found.Add(new SearchHit(chat.Id, sourceType, sourceId, snippet) { TurnIndex = turn, Source = "folder" });
            }

            foreach (var file in files)
            {
                var number = file.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (CheckpointFiles.Read(file.Path) is { } body) Consider("checkpoint", number, null, body);
            }
            if (scanLog)
            {
                var scan = SessionLog.Read(_paths.EventsPath(chat.Id), outOfTime: () => elapsed() >= budget,
                    onMessage: (turn, _, text) =>
                    {
                        if (row is null || turn >= row.Turns)
                            Consider("turn", turn.ToString(System.Globalization.CultureInfo.InvariantCulture), turn, text);
                    });
                truncated |= !scan.Complete;
            }
            found.Reverse();
            folderHits.AddRange(found);
        }

        var hits = new List<SearchHit>();
        for (var i = 0; i < Math.Max(folderHits.Count, dbHits.Count) && hits.Count < take; i++)
        {
            if (i < folderHits.Count) hits.Add(folderHits[i]);
            if (i < dbHits.Count && hits.Count < take) hits.Add(dbHits[i]);
        }
        truncated |= folderHits.Count + dbHits.Count > hits.Count || skipped > 0;

        return new SearchResult(terms!, tokens, take, hits)
        {
            Truncated = truncated,
            ChatsSkipped = skipped == 0 ? null : skipped,
            Coverage = folderHits.Count > 0 || conn is null || folders.Any(f => !rows.ContainsKey(f.Id)) ? Caps.FolderCoverage : Caps.Coverage,
            Warning = warning ?? (listed ? null : "session-state could not be listed; chats that exist only there were not searched."),
        };
    }

    private static HashSet<(string Id, long Number)> StoredCheckpoints(SqliteConnection? conn)
    {
        var stored = new HashSet<(string, long)>();
        if (conn is null) return stored;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT session_id, checkpoint_number FROM checkpoints";
        using var r = cmd.ExecuteReader();
        while (r.Read()) stored.Add((r.GetString(0), r.GetInt64(1)));
        return stored;
    }

    /// <summary>A bounded excerpt around the first term when every term occurs as a whole word, otherwise null.</summary>
    private static string? Snippet(string text, IReadOnlyList<string> terms)
    {
        var first = -1;
        var length = 0;
        foreach (var term in terms)
        {
            var at = IndexOfWord(text, term);
            if (at < 0) return null;
            if (first < 0) { first = at; length = term.Length; }
        }
        var start = Math.Max(0, first - 60);
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        var end = Math.Min(text.Length, first + length + 100);
        if (end < text.Length && char.IsHighSurrogate(text[end - 1])) end--;
        var excerpt = (start > 0 ? "..." : "") + text[start..first] + "[" + text.Substring(first, length) + "]"
            + text[(first + length)..end] + (end < text.Length ? "..." : "");
        return TextUtil.Cap(TextUtil.Collapse(excerpt), Caps.SnippetChars, out _);
    }

    private static int IndexOfWord(string text, string term)
    {
        for (var at = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); at >= 0;
             at = text.IndexOf(term, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var after = at + term.Length;
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (after >= text.Length || !char.IsLetterOrDigit(text[after])))
                return at;
        }
        return -1;
    }

    /// <summary>How many chats with content have no database row, for the commands that read only the database.</summary>
    public int CountUnindexedChats()
    {
        var folders = FolderChats(out _);
        if (folders.Count == 0) return 0;
        try
        {
            using var conn = Open();
            var rows = Rows(conn).Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return folders.Count(f => f.HasLog && !rows.Contains(f.Id));
        }
        catch (ToolkitException)
        {
            return 0;
        }
    }
}
