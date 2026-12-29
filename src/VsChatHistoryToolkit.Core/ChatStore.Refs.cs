namespace VsChatHistoryToolkit;

public sealed partial class ChatStore
{
    private const string UnreadRefsNote = "{0} chat log(s) were not read completely; matches may be missing.";

    /// <summary>The branches, head commits and work item ids one chat's log records.</summary>
    public RefsResult Refs(string id)
    {
        StorePaths.ValidateSessionId(id);
        var chat = SessionCatalog.Get(_paths, id)
            ?? throw new ToolkitException(ErrorKind.NotFound, "No session folder exists for this chat.");
        var elapsed = StartTimer();
        var budget = TimeSpan.FromSeconds(Caps.FolderScanMaxSeconds);
        var data = chat.HasLog ? LogRefs.Read(_paths.EventsPath(chat.Id), () => elapsed() >= budget) : new LogRefsData();
        var recorded = data.Branches.Count + data.Commits.Count + data.WorkItems.Count > 0;
        var cut = data.Branches.Count > Caps.StatsTop || data.Commits.Count > Caps.StatsTop || data.WorkItems.Count > Caps.StatsTop;
        return new RefsResult(id, recorded, recorded ? null : "The log records no branch, commit or work item.",
            data.Branches.Take(Caps.StatsTop).ToList(), data.Commits.Take(Caps.StatsTop).ToList(), data.WorkItems.Take(Caps.StatsTop).ToList())
        {
            Coverage = Caps.FolderCoverage,
            Truncated = cut || !data.Complete,
            Warning = data.Complete ? null : string.Format(UnreadRefsNote, 1),
        };
    }

    /// <summary>Chats whose log records a head commit starting with <paramref name="commit"/>, or the work item. Newest first.</summary>
    public RefSearchResult FindByRef(string? commit, long? workItem, int? limit)
    {
        if (commit is null == workItem is null)
            throw new ToolkitException(ErrorKind.Usage, "Give exactly one of --commit or --work-item.");
        if (commit is not null && !LogRefs.IsHex(commit))
            throw new ToolkitException(ErrorKind.Usage, "--commit needs 7 to 64 hexadecimal characters.");
        if (workItem is <= 0)
            throw new ToolkitException(ErrorKind.Usage, "--work-item needs a positive number.");
        var take = Caps.ClampLimit(limit, out var clamped);
        var elapsed = StartTimer();
        var budget = TimeSpan.FromSeconds(Caps.FolderScanMaxSeconds);
        var chats = FolderChats(out var listed);

        var found = new List<RefChat>();
        var unread = 0;
        var truncated = clamped;
        foreach (var chat in chats.Where(c => c.HasLog).OrderByDescending(c => c.Activity, StringComparer.Ordinal))
        {
            if (elapsed() >= budget) { unread++; continue; }
            var data = LogRefs.Read(_paths.EventsPath(chat.Id), () => elapsed() >= budget);
            if (!data.Complete) unread++;
            var match = commit is not null
                ? data.Commits.Any(c => c.StartsWith(commit, StringComparison.OrdinalIgnoreCase))
                : data.WorkItems.Contains(workItem!.Value);
            if (!match) continue;
            if (found.Count == take) { truncated = true; break; }
            var (title, source, cut) = ResolveTitle(chat.Id, null);
            truncated |= cut;
            found.Add(new RefChat(chat.Id, title, source, chat.Activity));
        }

        var warnings = new List<string>();
        if (!listed) warnings.Add("session-state could not be listed; matches may be missing.");
        if (unread > 0) warnings.Add(string.Format(UnreadRefsNote, unread));
        return new RefSearchResult(take, found)
        {
            Coverage = Caps.FolderCoverage,
            Truncated = truncated || unread > 0 || !listed,
            Warning = warnings.Count == 0 ? null : string.Join(" ", warnings),
        };
    }
}
