using System.Diagnostics;
using System.Text.Json;
using ClaudeTaskbar.Models;

namespace ClaudeTaskbar;

/// <summary>
/// Codex sessions open in the VS Code extension (openai.chatgpt), read passively from
/// Codex's own files. Nothing is installed into Codex and no hook runs.
///
/// Verified on this machine, 2026-12-18 (extension 26.1215.22330, codex-cli 0.179.0-alpha;
/// all of it is Codex's internal layout, so every read degrades to "no Codex circles", never
/// to a guess):
/// - A thread is alive while `~/.codex/thread-writer-locks/&lt;thread id&gt;.lock` is held open
///   by a codex.exe (FileHolders shows the holder). That is the existence signal: no timer and
///   no tab-list lag. The holder also says which window (CodexHosts). Its write time is when
///   the thread was loaded.
/// - Loaded is not the same as open: a window's Codex keeps every thread it has opened, so one
///   that was clicked in the sidebar and left again still holds its lock. BUG found live,
///   2026-12-27 (a circle for a thread that was open nowhere, in a window of another folder):
///   see MarkSuperseded, and SessionStore.ResolveCodexWindow for the window.
/// - The thread's history is `~/.codex/sessions/YYYY/MM/DD/rollout-&lt;time&gt;-&lt;id&gt;.jsonl`. Its
///   first record, `session_meta`, has `cwd` and `source` ("vscode" for the extension; a
///   terminal session has another, and isn't shown). The turn lifecycle is `event_msg`
///   records of type `task_started` (a turn is running), `task_complete` (it finished) and
///   `turn_aborted` (the user interrupted); `token_count` carries the running total.
/// - `~/.codex/session_index.jsonl` maps the thread id to the name its tab shows.
///
/// What Codex does not record, so what this can't show: a pending approval or question (no
/// event for it in any rollout seen; the documented hook event `PermissionRequest` is not
/// used here), subagents and background commands. Those stay missing rather than guessed
/// (P5): a turn waiting on approval reads as working.
///
/// Documented separately (developers.openai.com/codex/hooks, read 2026-12-18): CODEX_HOME
/// moves the whole folder, which is honoured.
/// </summary>
public static class CodexSessions
{
    public const string Prefix = "codex:";

    public static bool IsCodex(string sessionId) => sessionId.StartsWith(Prefix, StringComparison.Ordinal);

    public static string RawId(string sessionId) => IsCodex(sessionId) ? sessionId[Prefix.Length..] : sessionId;

    private static string Home =>
        Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } h
            ? h
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    // ---- Which threads are alive.

    private const int ErrorLockViolation = unchecked((int)0x80070021);
    private static readonly TimeSpan RetryHolderAfter = TimeSpan.FromSeconds(5);
    private static readonly Dictionary<string, (uint? Holder, DateTime LoadedUtc, DateTime AskedAt)> Holders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The Codex process holding this thread's writer lock, or null. An unanswered
    /// question repeats the last answer, and with none counts as not alive (a missing signal
    /// never makes a circle).
    ///
    /// Whether the lock is held is asked on every read, cheaply (IsLocked). Which process holds
    /// it is not: that makes Windows walk every open handle on the system (about 55 ms of CPU),
    /// so the answer is kept until the lock is taken again or that process ends.</summary>
    private static uint? HolderOf(string lockFile)
    {
        Holders.TryGetValue(lockFile, out var known);
        switch (IsLocked(lockFile))
        {
            case false: Holders.Remove(lockFile); return null;
            case null: return known.Holder;
        }
        var loaded = File.GetLastWriteTimeUtc(lockFile); // Codex writes it when it takes the lock
        if (known.LoadedUtc == loaded
            && (known.Holder is { } pid ? IsAlive(pid) : DateTime.UtcNow - known.AskedAt < RetryHolderAfter)) return known.Holder;
        var holder = FileHolders.Of(lockFile)?.Where(IsCodexProcess).Select(p => (uint?)p).FirstOrDefault();
        Holders[lockFile] = (holder, loaded, DateTime.UtcNow);
        return holder;
    }

    /// <summary>Whether Codex's lock on the file is held, or null when that can't be told. Codex
    /// locks a range of the file (LockFileEx), so reading it fails with ERROR_LOCK_VIOLATION
    /// exactly while a thread is loaded (checked 2026-12-27). The read shares everything and
    /// locks nothing, so it can't get in the way of Codex's own open or lock.</summary>
    public static bool? IsLocked(string lockFile)
    {
        try
        {
            using var fs = new FileStream(lockFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            fs.Read(new byte[1], 0, 1);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (IOException ex) when (ex.HResult == ErrorLockViolation) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static bool IsAlive(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsCodexProcess(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return p.ProcessName.StartsWith("codex", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false; // gone since
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return true; // alive but not inspectable: it does hold the lock
        }
    }

    // ---- Reading the sessions.

    /// <summary>Every VS Code Codex thread that is alive, as sessions without a window yet
    /// (SessionStore resolves that).</summary>
    public static List<SessionState> Read()
    {
        var loaded = new List<(SessionState Session, uint Holder, DateTime LoadedUtc)>();
        try
        {
            var locks = Path.Combine(Home, "thread-writer-locks");
            if (!Directory.Exists(locks)) return new List<SessionState>();
            var titles = Titles();
            foreach (var lockFile in Directory.EnumerateFiles(locks, "*.lock"))
            {
                var id = Path.GetFileNameWithoutExtension(lockFile);
                if (!Guid.TryParse(id, out _) || HolderOf(lockFile) is not { } holder) continue; // also skips ".coordination.lock"
                var rollout = RolloutFor(id);
                if (rollout == null) continue;
                var scan = ScanRollout(rollout);
                if (scan == null || scan.Source != "vscode" || string.IsNullOrEmpty(scan.Cwd)) continue;

                var state = scan.Kind switch
                {
                    "working" => "working",
                    "idle" or "aborted" => "idle", // an interrupt is the user's own act, not an error
                    _ => "start",
                };
                loaded.Add((new SessionState
                {
                    SessionId = Prefix + id,
                    Cwd = scan.Cwd,
                    State = state,
                    UpdatedAtUtc = scan.KindUtc ?? scan.MetaUtc ?? DateTime.UtcNow - TimeSpan.FromDays(1), // no time at all: long idle, never "just now" (P5)
                    TranscriptPath = rollout,
                    Provider = "codex",
                    TokensTotal = scan.Tokens,
                    TabTitle = titles.GetValueOrDefault(id),
                    HostWorkspaceHash = CodexHosts.WorkspaceHashOf(holder),
                }, holder, File.GetLastWriteTimeUtc(lockFile)));
            }
        }
        catch (Exception ex)
        {
            DiagLog.Write($"codex: read failed: {ex.GetType().Name}: {ex.Message}");
        }
        MarkSuperseded(loaded);
        return loaded.Select(l => l.Session).ToList();
    }

    /// <summary>Marks the threads that were only looked at: nothing has happened in them since
    /// their window's Codex loaded them, and it has loaded another one later. Codex records no
    /// "closed", so this is what tells a thread left behind from the one on screen. A thread
    /// with a turn since it was loaded was used there, and keeps its circle.</summary>
    public static void MarkSuperseded(List<(SessionState Session, uint Holder, DateTime LoadedUtc)> loaded)
    {
        foreach (var window in loaded.GroupBy(l => l.Holder))
        {
            var latest = window.Max(l => l.LoadedUtc);
            foreach (var (s, _, at) in window)
                s.IsSuperseded = at < latest && s.State != "working" && s.UpdatedAtUtc < at;
        }
    }

    // ---- Rollout files.

    private static readonly Dictionary<string, (string? Path, DateTime CheckedAt)> RolloutPaths = new(StringComparer.OrdinalIgnoreCase);

    private static string? RolloutFor(string id)
    {
        if (RolloutPaths.TryGetValue(id, out var known))
        {
            if (known.Path != null && File.Exists(known.Path)) return known.Path;
            if (known.Path == null && DateTime.UtcNow - known.CheckedAt < TimeSpan.FromSeconds(5)) return null;
        }
        string? found = null;
        var sessions = Path.Combine(Home, "sessions");
        if (Directory.Exists(sessions))
            found = Directory.EnumerateFiles(sessions, $"rollout-*-{id}.jsonl", SearchOption.AllDirectories).FirstOrDefault();
        RolloutPaths[id] = (found, DateTime.UtcNow);
        return found;
    }

    private sealed class Scan
    {
        public long Offset;
        public string? Cwd, Source;
        public DateTime? MetaUtc;
        public string? Kind; // working | idle | aborted: the last lifecycle record
        public DateTime? KindUtc;
        public long? Tokens;
    }

    private static readonly Dictionary<string, Scan> Scans = new(StringComparer.OrdinalIgnoreCase);

    private static readonly byte[][] Markers =
    {
        "\"session_meta\""u8.ToArray(), "\"task_started\""u8.ToArray(), "\"task_complete\""u8.ToArray(),
        "\"turn_aborted\""u8.ToArray(), "\"token_count\""u8.ToArray(),
    };

    /// <summary>The rollout's state, read incrementally: only the bytes appended since the last
    /// call, and only the lines that mention one of the record types that matter (a rollout
    /// reaches tens of MB). Null when it can't be read.</summary>
    private static Scan? ScanRollout(string path)
    {
        try
        {
            if (!Scans.TryGetValue(path, out var scan)) Scans[path] = scan = new Scan();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < scan.Offset) Scans[path] = scan = new Scan(); // rewritten: start over
            if (fs.Length == scan.Offset) return scan;

            fs.Seek(scan.Offset, SeekOrigin.Begin);
            var chunk = new byte[1 << 20];
            var pending = new MemoryStream(); // a line spanning chunk boundaries
            var consumed = scan.Offset;
            int n;
            while ((n = fs.Read(chunk, 0, chunk.Length)) > 0)
            {
                var from = 0;
                while (true)
                {
                    var nl = Array.IndexOf(chunk, (byte)'\n', from, n - from);
                    if (nl < 0) break;
                    ReadOnlySpan<byte> line;
                    if (pending.Length > 0)
                    {
                        pending.Write(chunk, from, nl - from);
                        line = pending.ToArray();
                        pending.SetLength(0);
                    }
                    else line = new ReadOnlySpan<byte>(chunk, from, nl - from);
                    consumed += line.Length + 1;
                    from = nl + 1;
                    foreach (var m in Markers)
                    {
                        if (line.IndexOf(m) < 0) continue;
                        Apply(System.Text.Encoding.UTF8.GetString(line), scan);
                        break;
                    }
                }
                pending.Write(chunk, from, n - from);
            }
            scan.Offset = consumed;
            return scan;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // locked or gone: no claim either way
        }
    }

    private static void Apply(string line, Scan scan)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var type = Str(root, "type");
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) return;
            var at = root.TryGetProperty("timestamp", out var ts) && ts.TryGetDateTime(out var dt) ? dt.ToUniversalTime() : (DateTime?)null;

            if (type == "session_meta")
            {
                scan.Cwd = Str(payload, "cwd");
                scan.Source = Str(payload, "source");
                scan.MetaUtc = at;
                return;
            }
            if (type != "event_msg") return;
            switch (Str(payload, "type"))
            {
                case "task_started": scan.Kind = "working"; scan.KindUtc = at; break;
                case "task_complete": scan.Kind = "idle"; scan.KindUtc = at; break;
                case "turn_aborted": scan.Kind = "aborted"; scan.KindUtc = at; break;
                case "token_count":
                    if (payload.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                        && info.TryGetProperty("total_token_usage", out var tu) && tu.ValueKind == JsonValueKind.Object
                        && tu.TryGetProperty("total_tokens", out var tt) && tt.TryGetInt64(out var total))
                        scan.Tokens = total;
                    break;
            }
        }
        catch (JsonException) { }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---- Thread names.

    private static DateTime _titlesMtime;
    private static Dictionary<string, string> _titles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Thread id to the name its tab shows: the newest line of session_index.jsonl
    /// for that id (a renamed thread has several).</summary>
    private static Dictionary<string, string> Titles()
    {
        try
        {
            var path = Path.Combine(Home, "session_index.jsonl");
            if (!File.Exists(path)) return _titles;
            var mtime = File.GetLastWriteTimeUtc(path);
            if (mtime == _titlesMtime) return _titles;
            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (Str(doc.RootElement, "id") is { } id && Str(doc.RootElement, "thread_name") is { Length: > 0 } name) titles[id] = name;
                }
                catch (JsonException) { }
            }
            _titles = titles;
            _titlesMtime = mtime;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // keep the last names read
        }
        return _titles;
    }
}
