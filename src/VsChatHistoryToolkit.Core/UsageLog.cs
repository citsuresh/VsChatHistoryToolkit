using System.Text.Json;

namespace VsChatHistoryToolkit;

/// <summary>Token and cost counters as a log states them.</summary>
internal record struct Counters(long Requests, long Input, long Output, long CacheRead, long CacheWrite, long Reasoning, long NanoAiu)
{
    public readonly bool IsZero => this == default;

    public static Counters operator +(Counters a, Counters b) => new(a.Requests + b.Requests, a.Input + b.Input, a.Output + b.Output,
        a.CacheRead + b.CacheRead, a.CacheWrite + b.CacheWrite, a.Reasoning + b.Reasoning, a.NanoAiu + b.NanoAiu);

    /// <summary>What <paramref name="a"/> has beyond <paramref name="b"/>; never below zero.</summary>
    public static Counters operator -(Counters a, Counters b) => new(Math.Max(0, a.Requests - b.Requests), Math.Max(0, a.Input - b.Input),
        Math.Max(0, a.Output - b.Output), Math.Max(0, a.CacheRead - b.CacheRead), Math.Max(0, a.CacheWrite - b.CacheWrite),
        Math.Max(0, a.Reasoning - b.Reasoning), Math.Max(0, a.NanoAiu - b.NanoAiu));
}

/// <summary>One model request (session.usage_record) or one context compaction.</summary>
internal sealed record LogRequest(
    string Model, Counters Use, double Cost, long DurationMs, string? At, int? TurnIndex, string? AgentId,
    string? Effort = null, string? Initiator = null, string? FinishReason = null, long? ContentFiltered = null);

internal sealed record LogFile(string Path, string Tool, int? TurnIndex, string? At);

internal sealed class UsageLogData
{
    public List<LogRequest> Requests { get; } = new();
    public List<LogRequest> Compactions { get; } = new();
    /// <summary>Per model, what the latest shutdown or checkpoint total holds beyond the request records before it.</summary>
    public Dictionary<string, Counters> Gap { get; } = new(StringComparer.Ordinal);
    /// <summary>Cost in the latest total that neither records nor compactions before it account for.</summary>
    public long GapNanoAiu { get; set; }
    public List<LogFile> Files { get; } = new();
    public List<(int Index, string? At, string? Text)> Turns { get; } = new();
    public bool Complete { get; set; } = true;
}

/// <summary>
/// Reads usage figures and edited file paths from events.jsonl. File contents, patch text and tool results are not kept.
/// </summary>
internal static class UsageLog
{
    private static readonly string[] EditTools =
    {
        "create_file", "replace_string_in_file", "multi_replace_string_in_file", "remove_file", "edit_file",
        "str_replace_based_edit_tool", "vs_apply_patch", "apply_patch", "create", "edit",
    };

    private static readonly string[] PathKeys = { "filePath", "path", "filename" };

    private static readonly string[] PatchHeaders = { "*** Add File: ", "*** Update File: ", "*** Delete File: ", "*** Move to: " };

    public static UsageLogData Read(string path, Func<bool>? outOfTime = null)
    {
        var data = new UsageLogData();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, List<LogFile>>(StringComparer.Ordinal);
        var recorded = new Dictionary<string, Counters>(StringComparer.Ordinal);   // requests, per model
        var compacted = new Dictionary<string, long>(StringComparer.Ordinal);      // compaction cost, per model
        var turns = 0;

        void Line(ReadOnlyMemory<byte> line)
        {
            var span = line.Span;
            var usage = span.IndexOf("session.usage_record"u8) >= 0 || span.IndexOf("session.compaction_complete"u8) >= 0
                || span.IndexOf("session.usage_checkpoint"u8) >= 0 || span.IndexOf("session.shutdown"u8) >= 0;
            var tool = span.IndexOf("tool.execution_"u8) >= 0
                && (span.IndexOf("tool.execution_start"u8) >= 0 ? NamesEditTool(span) : pending.Count > 0);
            if (!usage && !tool && span.IndexOf("user.message"u8) < 0) return;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = Text(root, "type");
                var body = Property(root, "data");
                if (body.ValueKind != JsonValueKind.Object) return;
                var at = SessionCatalog.Normalize(Text(root, "timestamp"));
                var agent = Text(root, "agentId") ?? Text(body, "agentId");

                switch (type)
                {
                    case "user.message" when agent is null:
                        data.Turns.Add((turns++, at, Text(body, "content")));
                        break;

                    case "session.usage_record":
                    {
                        var u = Property(body, "usage");
                        if (u.ValueKind != JsonValueKind.Object) return;
                        var id = Text(Property(u, "accounting"), "usageId");
                        if (id is not null && !ids.Add(id)) return;
                        var model = Text(u, "model") ?? "";
                        var use = Read(u) with { Requests = 1 };
                        data.Requests.Add(new LogRequest(model, use, Number(u, "cost"), Long(u, "duration"), at,
                            turns > 0 ? turns - 1 : null, agent, Text(u, "reasoningEffort"), Text(u, "initiator"),
                            Text(u, "finishReason"), Flag(u, "contentFilterTriggered")));
                        recorded[model] = recorded.GetValueOrDefault(model) + use;
                        break;
                    }

                    case "session.compaction_complete":
                    {
                        var u = Property(body, "compactionTokensUsed");
                        if (u.ValueKind != JsonValueKind.Object) return;
                        var model = Text(u, "model") ?? Text(body, "model") ?? "";
                        var use = Read(u);
                        if (use.IsZero) return;
                        data.Compactions.Add(new LogRequest(model, use, 0, Long(u, "duration"), at, null, agent));
                        compacted[model] = compacted.GetValueOrDefault(model) + use.NanoAiu;
                        break;
                    }

                    case "session.usage_checkpoint":
                        Snapshot(body, Property(body, "accountingSnapshot"));
                        break;

                    case "session.shutdown":
                        Snapshot(body, body);
                        break;

                    case "tool.execution_start":
                    {
                        var name = Text(body, "toolName") ?? Text(body, "name");
                        var call = Text(body, "toolCallId");
                        if (name is null || call is null || !EditTools.Contains(name)) return;
                        var files = Paths(Property(body, "arguments"))
                            .Select(p => new LogFile(p, name, turns > 0 ? turns - 1 : null, at)).ToList();
                        if (files.Count > 0) pending[call] = files;
                        break;
                    }

                    case "tool.execution_complete":
                    {
                        if (Text(body, "toolCallId") is { } done && pending.Remove(done, out var files)
                            && Property(body, "success").ValueKind == JsonValueKind.True)
                            data.Files.AddRange(files);
                        break;
                    }
                }
            }
            catch (JsonException)
            {
                // A half-written last line is expected while Visual Studio is running.
            }
        }

        // Shutdown and checkpoint totals are cumulative, so only the latest one counts.
        void Snapshot(JsonElement body, JsonElement metrics)
        {
            var models = Property(metrics, "modelMetrics");
            if (models.ValueKind == JsonValueKind.Object)
            {
                data.Gap.Clear();
                foreach (var model in models.EnumerateObject())
                {
                    var use = Read(Property(model.Value, "usage")) with
                    {
                        Requests = Long(Property(model.Value, "requests"), "count"),
                        NanoAiu = Long(model.Value, "totalNanoAiu"),
                    };
                    var known = recorded.GetValueOrDefault(model.Name);
                    known.NanoAiu += compacted.GetValueOrDefault(model.Name);
                    var gap = use - known;
                    if (!gap.IsZero) data.Gap[model.Name] = gap;
                }
            }
            if (Property(body, "totalNanoAiu").ValueKind == JsonValueKind.Number)
                data.GapNanoAiu = Math.Max(0, Long(body, "totalNanoAiu") - recorded.Values.Sum(c => c.NanoAiu) - compacted.Values.Sum());
        }

        data.Complete = LogLines.Read(path, Line, outOfTime);
        return data;
    }

    private static bool NamesEditTool(ReadOnlySpan<byte> line)
    {
        // "edit", "create" and the patch tools all contain one of these.
        return line.IndexOf("_file"u8) >= 0 || line.IndexOf("edit"u8) >= 0 || line.IndexOf("patch"u8) >= 0
            || line.IndexOf("create"u8) >= 0;
    }

    private static IEnumerable<string> Paths(JsonElement arguments)
    {
        if (arguments.ValueKind == JsonValueKind.String)
            return PatchPaths(arguments.GetString()!);
        var found = new List<string>();
        if (arguments.ValueKind != JsonValueKind.Object) return found;
        foreach (var key in PathKeys)
            if (Text(arguments, key) is { Length: > 0 } p) { found.Add(p); break; }
        if (Property(arguments, "replacements") is { ValueKind: JsonValueKind.Array } replacements)
            foreach (var item in replacements.EnumerateArray())
                if (Text(item, "filePath") is { Length: > 0 } p) found.Add(p);
        foreach (var key in new[] { "patch", "input" })
            if (Text(arguments, key) is { } patch) found.AddRange(PatchPaths(patch));
        return found.Distinct(StringComparer.Ordinal);
    }

    /// <summary>Only the file names in the patch headers are taken.</summary>
    private static IEnumerable<string> PatchPaths(string patch)
    {
        var found = new List<string>();
        foreach (var line in patch.Split('\n'))
            foreach (var header in PatchHeaders)
                if (line.StartsWith(header, StringComparison.Ordinal) && line[header.Length..].Trim() is { Length: > 0 } p)
                    found.Add(p);
        return found.Distinct(StringComparer.Ordinal);
    }

    private static Counters Read(JsonElement u) => new(0, Long(u, "inputTokens"), Long(u, "outputTokens"), Long(u, "cacheReadTokens"),
        Long(u, "cacheWriteTokens"), Long(u, "reasoningTokens"), Long(Property(u, "copilotUsage"), "totalNanoAiu"));

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var found) ? found : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    /// <summary>1 or 0 for a recorded boolean; null when the log does not say.</summary>
    private static long? Flag(JsonElement value, string name) =>
        Property(value, name).ValueKind switch { JsonValueKind.True => 1, JsonValueKind.False => 0, _ => null };

    private static double Number(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var n) && double.IsFinite(n) && n > 0 ? n : 0;

    private static long Long(JsonElement value, string name)
    {
        var v = Property(value, name);
        if (v.ValueKind != JsonValueKind.Number) return 0;
        if (v.TryGetInt64(out var n)) return Math.Max(0, n);
        return v.TryGetDouble(out var d) && d > 0 && d < long.MaxValue ? (long)Math.Round(d) : 0;
    }
}
