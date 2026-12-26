using System.Text.Json;

namespace VsChatHistoryToolkit;

/// <summary>A user message and the last main-agent message that followed it.</summary>
internal sealed record LogTurn(int Index, string? Timestamp, string? User, string? Reply);

/// <param name="Complete">False when a cap, the time budget or a read error stopped part of the log from being read.</param>
/// <param name="Recognised">False when the file has content but does not look like an event log.</param>
internal sealed record LogScan(int TurnCount, string? FirstUser, string? LastTimestamp, bool Complete, bool Recognised);

/// <summary>
/// Streams the conversation out of events.jsonl. Only user.message and assistant.message content of the main agent is
/// read; tool arguments, results and reasoning are never looked at. A turn is one user message.
/// </summary>
internal static class SessionLog
{
    public static LogScan Read(string path, Action<LogTurn>? onTurn = null, Action<int, string, string>? onMessage = null,
        Func<bool>? outOfTime = null)
    {
        var count = 0;
        string? firstUser = null, lastTimestamp = null, userText = null, userTime = null, reply = null;
        var complete = true;
        var recognised = true;
        var firstLine = true;

        void EndTurn()
        {
            if (count > 0) onTurn?.Invoke(new LogTurn(count - 1, userTime, userText, reply));
        }

        void Line(ReadOnlyMemory<byte> line)
        {
            if (line.Length >= 3 && line.Span[0] == 0xEF && line.Span[1] == 0xBB && line.Span[2] == 0xBF) line = line[3..];
            if (line.Length == 0) return;
            var check = firstLine;
            firstLine = false;
            var span = line.Span;
            if (!check && span.IndexOf("user.message"u8) < 0 && span.IndexOf("assistant.message"u8) < 0) return;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = Text(root, "type");
                if (check && type is null) recognised = false;
                if (type is not ("user.message" or "assistant.message")) return;
                if (root.TryGetProperty("agentId", out _)) return;
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                    || data.TryGetProperty("agentId", out _)) return;

                var content = Text(data, "content");
                if (type == "user.message")
                {
                    EndTurn();
                    count++;
                    userText = content;
                    userTime = SessionCatalog.Normalize(Text(root, "timestamp"));
                    reply = null;
                    firstUser ??= content;
                    lastTimestamp = userTime ?? lastTimestamp;
                    if (!string.IsNullOrEmpty(content)) onMessage?.Invoke(count - 1, "user", content);
                }
                else if (count > 0 && !string.IsNullOrEmpty(content))
                {
                    reply = content;
                    onMessage?.Invoke(count - 1, "assistant", content);
                }
            }
            catch (JsonException)
            {
                // A half-written last line is expected while Visual Studio is running.
                if (check && span[0] != (byte)'{') recognised = false;
            }
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                65536, FileOptions.SequentialScan);
            var buffer = new byte[65536];
            var pending = new MemoryStream();
            var tooLong = false;
            long total = 0;
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > Caps.SessionLogMaxBytes || outOfTime?.Invoke() == true) { complete = false; break; }

                var start = 0;
                while (start < read)
                {
                    var newline = Array.IndexOf(buffer, (byte)'\n', start, read - start);
                    var end = newline < 0 ? read : newline;
                    if (!tooLong && pending.Length + (end - start) > Caps.SessionLogMaxLineBytes)
                    {
                        tooLong = true;
                        complete = false;
                        pending.SetLength(0);
                    }
                    if (!tooLong) pending.Write(buffer, start, end - start);
                    if (newline < 0) break;

                    if (!tooLong) Line(pending.GetBuffer().AsMemory(0, (int)pending.Length));
                    pending.SetLength(0);
                    tooLong = false;
                    start = newline + 1;
                }
            }
            // Only a fully read file has a real last line; a cut one would be a fragment.
            if (read == 0 && !tooLong && pending.Length > 0) Line(pending.GetBuffer().AsMemory(0, (int)pending.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            complete = false;
        }

        EndTurn();
        return new LogScan(count, firstUser, lastTimestamp, complete, recognised);
    }

    private static string? Text(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
