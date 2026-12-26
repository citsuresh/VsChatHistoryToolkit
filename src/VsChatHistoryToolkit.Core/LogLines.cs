namespace VsChatHistoryToolkit;

/// <summary>Streams the lines of a log that Visual Studio may still be writing, within the session log caps.</summary>
internal static class LogLines
{
    /// <returns>False when a cap, the time budget or a read error stopped part of the log from being read.</returns>
    public static bool Read(string path, Action<ReadOnlyMemory<byte>> onLine, Func<bool>? outOfTime = null)
    {
        var complete = true;

        void Line(ReadOnlyMemory<byte> line)
        {
            if (line.Length >= 3 && line.Span[0] == 0xEF && line.Span[1] == 0xBB && line.Span[2] == 0xBF) line = line[3..];
            if (line.Length > 0) onLine(line);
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

        return complete;
    }
}
