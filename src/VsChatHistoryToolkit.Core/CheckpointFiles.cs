using System.Text.RegularExpressions;

namespace VsChatHistoryToolkit;

/// <param name="Path">The checkpoint's markdown file.</param>
internal sealed record CheckpointFile(long Number, string Title, string Path);

/// <summary>Reads checkpoints\index.md and checkpoints\NNN-*.md of a chat folder.</summary>
internal static partial class CheckpointFiles
{
    private const long MaxBytes = 1024 * 1024;

    public static List<CheckpointFile> List(StorePaths paths, string id)
    {
        var list = new List<CheckpointFile>();
        try
        {
            var dir = new DirectoryInfo(System.IO.Path.Combine(paths.SessionDir(id), "checkpoints"));
            if (!dir.Exists || dir.LinkTarget is not null) return list;

            var titles = new Dictionary<long, string>();
            var index = Read(System.IO.Path.Combine(dir.FullName, "index.md"));
            foreach (Match m in IndexRowRx().Matches(index ?? ""))
                if (long.TryParse(m.Groups[1].Value, out var n)) titles[n] = m.Groups[2].Value;

            foreach (var file in dir.EnumerateFiles("*.md"))
            {
                var m = FileRx().Match(file.Name);
                if (!m.Success || file.LinkTarget is not null || !long.TryParse(m.Groups[1].Value, out var number)) continue;
                list.Add(new CheckpointFile(number,
                    titles.TryGetValue(number, out var t) ? t : m.Groups[2].Value.Replace('-', ' '), file.FullName));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            list.Clear();
        }
        list.Sort((a, b) => a.Number.CompareTo(b.Number));
        return list;
    }

    public static string? Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.LinkTarget is not null || file.Length > MaxBytes) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The text between &lt;tag&gt; and &lt;/tag&gt;, or null.</summary>
    public static string? Section(string? text, string tag)
    {
        if (text is null) return null;
        var open = text.IndexOf("<" + tag + ">", StringComparison.Ordinal);
        if (open < 0) return null;
        open += tag.Length + 2;
        var close = text.LastIndexOf("</" + tag + ">", StringComparison.Ordinal);
        return close < open ? null : text[open..close].Trim();
    }

    [GeneratedRegex(@"^\|[ \t]*(\d+)[ \t]*\|[ \t]*(.*?)[ \t]*\|[^|\r\n]*\|[ \t\r]*$", RegexOptions.Multiline)]
    private static partial Regex IndexRowRx();

    [GeneratedRegex(@"^(\d+)-(.*)\.md$", RegexOptions.IgnoreCase)]
    private static partial Regex FileRx();
}
