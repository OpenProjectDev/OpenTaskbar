using System.Text.Json;

namespace ClaudeTaskbar;

/// <summary>
/// Sums real per-session token usage by reading the session's own transcript file
/// directly — confirmed real, not guessed: `transcript_path` is a documented common field
/// on every hook payload, and its JSONL schema was verified live against a real transcript
/// file.
///
/// Important correctness detail found by inspecting a real transcript, not assumed: a
/// single assistant API response can be split across MULTIPLE JSONL lines (one per content
/// block — thinking/tool_use/text), and every one of those lines carries an IDENTICAL copy
/// of that response's `usage` object under `message.usage`. Summing every line naively
/// overcounts (measured live: 996 usage-bearing lines but only 538 unique message ids in
/// one real transcript — summing all 996 would nearly double-count). Fixed by
/// deduplicating on `message.id` and counting each unique message's usage exactly once.
///
/// Deliberately reports only a raw token count, not a "% of quota used" progress bar: this
/// project has no locally-available, non-fabricated source for what the actual quota
/// ceiling is (Claude Code's `statusLine` command, which receives usage data, is never
/// invoked for VS Code extension sessions: tested 2026-09-27) — inventing a ceiling to
/// normalize against would be fabrication; every API or value used here must be verified.
///
/// Transcripts reach hundreds of MB, and the window that asks is parented to the taskbar, so
/// a slow read there would freeze the taskbar's own input. The file is therefore read on a
/// background task, only the part added since the last read, and asking returns what is
/// known so far (2026-12-22; it used to parse the whole file on every hover).
/// </summary>
public static class TranscriptTokenReader
{
    private sealed class Scan
    {
        public long Offset;                      // bytes read, up to the last complete line
        public long Total;
        public long? Known;                      // the total after the last finished read
        public bool Reading;
        public readonly HashSet<string> SeenMessageIds = new(StringComparer.Ordinal);
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Scan> Scans = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Total tokens (input + output + cache creation + cache read) actually billed
    /// across this session's transcript, as of the last finished read; null when nothing has
    /// been read yet or the file can't be (never guessed). Starts a background read when the
    /// file has grown, and calls <paramref name="onUpdated"/> from it when it finishes.</summary>
    public static long? GetTotalTokens(string? transcriptPath, Action onUpdated)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath)) return null;
        lock (Gate)
        {
            if (!Scans.TryGetValue(transcriptPath, out var scan)) Scans[transcriptPath] = scan = new Scan();
            if (!scan.Reading && LengthOf(transcriptPath) is { } length && length != scan.Offset)
            {
                scan.Reading = true;
                Task.Run(() =>
                {
                    var changed = false;
                    try { changed = Read(transcriptPath, scan); }
                    catch (Exception ex) { DiagLog.Write($"tokens: read failed for {transcriptPath}: {ex.GetType().Name}: {ex.Message}"); }
                    finally { lock (Gate) scan.Reading = false; }
                    if (changed) onUpdated();
                });
            }
            return scan.Known;
        }
    }

    private static long? LengthOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Adds what was appended since the last read. Only one runs per file at a time
    /// (Reading), so everything but Known is this read's alone. True if the total changed.</summary>
    private static bool Read(string path, Scan scan)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < scan.Offset) // rewritten: start over
        {
            scan.Offset = 0;
            scan.Total = 0;
            scan.SeenMessageIds.Clear();
        }
        fs.Seek(scan.Offset, SeekOrigin.Begin);
        var chunk = new byte[1 << 20];
        var pending = new MemoryStream(); // a line that spans chunk boundaries
        int n;
        while ((n = fs.Read(chunk, 0, chunk.Length)) > 0)
        {
            var from = 0;
            int nl;
            while ((nl = Array.IndexOf(chunk, (byte)'\n', from, n - from)) >= 0)
            {
                ReadOnlyMemory<byte> line = new(chunk, from, nl - from);
                if (pending.Length > 0)
                {
                    pending.Write(line.Span);
                    line = pending.ToArray();
                    pending.SetLength(0);
                }
                Add(line, scan);
                scan.Offset += line.Length + 1;
                from = nl + 1;
            }
            pending.Write(chunk, from, n - from);
        }
        lock (Gate)
        {
            if (scan.Known == scan.Total) return false;
            scan.Known = scan.Total;
            return true;
        }
    }

    private static readonly byte[] UsageKey = "\"usage\""u8.ToArray();

    private static void Add(ReadOnlyMemory<byte> line, Scan scan)
    {
        if (line.Span.IndexOf(UsageKey) < 0) return;
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                || !message.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object) return;

            // Dedup key: message.id identifies the underlying API response: every JSONL line
            // for the same response carries the same usage figures, so counting it more than
            // once would overcount actual token spend.
            var messageId = message.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
            if (string.IsNullOrEmpty(messageId) || !scan.SeenMessageIds.Add(messageId)) return;

            scan.Total += GetLong(usage, "input_tokens") + GetLong(usage, "output_tokens")
                + GetLong(usage, "cache_creation_input_tokens") + GetLong(usage, "cache_read_input_tokens");
        }
        catch (JsonException)
        {
            // One malformed line: skip it, don't let it abort the whole count.
        }
    }

    private static long GetLong(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v) ? v : 0;

    /// <summary>Human-friendly compact format (e.g. "48.2k", "1.3M") for the tooltip.</summary>
    public static string Format(long tokens) => tokens switch
    {
        >= 1_000_000 => $"{tokens / 1_000_000.0:0.#}M",
        >= 1_000 => $"{tokens / 1_000.0:0.#}k",
        _ => tokens.ToString(),
    };
}
