using System.Globalization;

namespace VsChatHistoryToolkit;

/// <summary>One chat as its session-state folder describes it.</summary>
/// <param name="Activity">The latest of updated_at and the log's modification time: no turn in the log can be newer.</param>
internal sealed record FolderChat(
    string Id,
    bool HasLog,
    bool HasYaml,
    string? Name,
    bool? UserNamed,
    string? Repository,
    string? Cwd,
    string? Branch,
    string? HostType,
    string? Created,
    string Activity);

/// <summary>Read-only discovery of chats in session-state. A chat is an id-shaped folder with a workspace.yaml or an events.jsonl.</summary>
internal static class SessionCatalog
{
    private const long MaxYamlBytes = 1024 * 1024;

    /// <summary>The folders Visual Studio keeps next to the chat folders.</summary>
    public static bool IsNonChatFolder(string name) => name.StartsWith('.') || name.Equals("files", StringComparison.OrdinalIgnoreCase);

    public static List<FolderChat> List(StorePaths paths, Func<string, IEnumerable<string>> listDirectories, out bool listed)
    {
        listed = true;
        var chats = new List<FolderChat>();
        try
        {
            if (!Directory.Exists(paths.SessionStateDir)) return chats;
            foreach (var dir in listDirectories(paths.SessionStateDir))
                if (Path.GetFileName(dir) is { } id && Get(paths, id) is { } chat)
                    chats.Add(chat);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            listed = false;
            chats.Clear();
        }
        return chats;
    }

    public static FolderChat? Get(StorePaths paths, string id)
    {
        if (IsNonChatFolder(id)) return null;
        try
        {
            var dir = new DirectoryInfo(paths.SessionDir(id));
            // A linked folder or file could lead outside the store, so links are not followed.
            if (!dir.Exists || dir.LinkTarget is not null) return null;

            var log = new FileInfo(paths.EventsPath(id));
            var yamlFile = new FileInfo(paths.WorkspaceYamlPath(id));
            var hasLog = log.Exists && log.LinkTarget is null;
            var yaml = yamlFile.Exists && yamlFile.LinkTarget is null && yamlFile.Length <= MaxYamlBytes ? ReadYaml(yamlFile.FullName) : null;
            if (!hasLog && yaml is null) return null;

            string? Value(string key) => yaml?.GetValue(key) is { Length: > 0 } v ? v : null;
            var userNamed = Value("user_named");
            var created = Normalize(Value("created_at"));
            var updated = Normalize(Value("updated_at"));
            var written = hasLog ? Format(log.LastWriteTimeUtc) : null;
            var activity = Later(updated, written) ?? created ?? Format(dir.LastWriteTimeUtc);

            return new FolderChat(id, hasLog, yaml is not null, Value("name"),
                userNamed?.Equals("true", StringComparison.OrdinalIgnoreCase),
                Value("repository"), Value("cwd"), Value("branch"), Value("host_type"), created, activity);
        }
        catch (Exception ex) when (ex is ToolkitException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static WorkspaceYaml? ReadYaml(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return WorkspaceYaml.Parse(ms.ToArray(), strict: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static string Format(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>Brings a timestamp to the database's shape so the two compare as text; null when unreadable.</summary>
    public static string? Normalize(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
            ? Format(dt.UtcDateTime)
            : null;

    private static string? Later(string? a, string? b) => a is null ? b : b is null ? a : string.CompareOrdinal(a, b) >= 0 ? a : b;
}
