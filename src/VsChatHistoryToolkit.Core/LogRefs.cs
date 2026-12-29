using System.Text.Json;

namespace VsChatHistoryToolkit;

/// <summary>What a session log says a chat worked on: branches, head commits and work item ids.</summary>
internal sealed class LogRefsData
{
    public SortedSet<string> Branches { get; } = new(StringComparer.Ordinal);
    public SortedSet<string> Commits { get; } = new(StringComparer.OrdinalIgnoreCase);
    public SortedSet<long> WorkItems { get; } = new();
    public bool Complete { get; set; } = true;
}

/// <summary>Reads only those values from events.jsonl; no message text or other tool arguments are kept.</summary>
internal static class LogRefs
{
    public static LogRefsData Read(string path, Func<bool>? outOfTime = null)
    {
        var data = new LogRefsData();

        void Line(ReadOnlyMemory<byte> line)
        {
            var span = line.Span;
            if (span.IndexOf("headCommit"u8) < 0 && span.IndexOf("workItemId"u8) < 0) return;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = Property(root, "type") is { ValueKind: JsonValueKind.String } t ? t.GetString() : null;
                var body = Property(root, "data");
                switch (type)
                {
                    case "session.start":
                    case "session.resume":
                        Context(Property(body, "context"));
                        break;
                    case "session.context_changed":
                        Context(body);
                        break;
                    case "tool.execution_start":
                        var item = Property(Property(body, "arguments"), "workItemId");
                        if ((item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var n)
                             || item.ValueKind == JsonValueKind.String && long.TryParse(item.GetString(), out n)) && n > 0)
                            data.WorkItems.Add(n);
                        break;
                }
            }
            catch (JsonException)
            {
                // A half-written last line is expected while Visual Studio is running.
            }
        }

        void Context(JsonElement context)
        {
            if (Property(context, "headCommit") is { ValueKind: JsonValueKind.String } c && IsHex(c.GetString()!))
                data.Commits.Add(c.GetString()!);
            if (Property(context, "branch") is { ValueKind: JsonValueKind.String } b && b.GetString() is { Length: > 0 } name)
                data.Branches.Add(TextUtil.Cap(TextUtil.Collapse(name), Caps.TitleChars, out _));
        }

        data.Complete = LogLines.Read(path, Line, outOfTime);
        return data;
    }

    public static bool IsHex(string text) => text.Length is >= 7 and <= 64 && text.All(char.IsAsciiHexDigit);

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) ? found : default;
}
