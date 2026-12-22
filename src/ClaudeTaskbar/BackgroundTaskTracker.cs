namespace ClaudeTaskbar;

/// <summary>
/// Counts a session's background shell commands that are still running.
///
/// BUG found live, 2026-10-19 (a false green: no agent or subagent was running, but the
/// session was still waiting on something and later sprang back to working). In one
/// project, Claude started a background Bash command (a loop waiting for a deploy) and
/// ended its turn ("I'll confirm once it's live"), so the Stop hook set it idle. When the
/// command finished, its task-notification started a new turn and the circle went orange
/// again.
///
/// Signal, verified live the same day: a background command writes its output to
/// `%TEMP%\claude\&lt;encoded project&gt;\&lt;sessionId&gt;\tasks\&lt;taskId&gt;.output`, and the file
/// stays open for writing while the command runs. Opening it with FileShare.Read (refusing
/// to share with writers) fails with a sharing violation exactly while it is held. A test
/// background command was "held" while running; the finished deploy loop's file and every
/// other finished file were "free". This uses no timers: the OS reports whether the process
/// still has the file open.
///
/// Subagent task files (ids starting with "a") are left to SubagentTracker. A foreground
/// command's file is also held, but only during a turn that is already "working".
/// Known trade-off: a command that never ends, such as a dev server left running, keeps the
/// session yellow ("background") for as long as it runs. The tooltip says why.
///
/// BUG found live, 2026-12-22 (a session with nothing running stayed yellow): stopping a
/// command (TaskStop) killed Git Bash in the middle of a fork, and the child it had just
/// created was left behind: one thread, still suspended, no CPU time, no parent. It can never
/// run or exit by itself, but it inherited the output file and holds it open. So a held file
/// counts only while some process holding it can run (HasRunnableHolder).
/// </summary>
public static class BackgroundTaskTracker
{
    public static int CountRunning(string? transcriptPath, string sessionId)
    {
        if (string.IsNullOrEmpty(transcriptPath)) return 0;
        try
        {
            // Task ids, so a Monitor whose file happens to be held isn't counted twice.
            var running = new HashSet<string>(StringComparer.Ordinal);
            var dir = FindTasksDir(sessionId);
            if (dir != null)
            {
                foreach (var file in Directory.EnumerateFiles(dir, "*.output"))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    if (id.StartsWith('a')) continue;
                    if (IsRunning(file)) running.Add(id);
                }
            }
            // The files the transcript itself names (they can sit under another session id's
            // folder), then the running Monitors.
            foreach (var (id, path) in TranscriptTasks.BackgroundOutputs(transcriptPath))
                if (!running.Contains(id) && File.Exists(path) && IsRunning(path)) running.Add(id);
            running.UnionWith(TranscriptTasks.Running(transcriptPath));
            return running.Count;
        }
        catch (Exception ex)
        {
            DiagLog.Write($"background tasks: failed for {sessionId[..8]}: {ex.GetType().Name}: {ex.Message}");
            return 0;
        }
    }

    private static readonly Dictionary<string, string> TasksDirs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The session's tasks folder, `%TEMP%\claude\&lt;project folder&gt;\&lt;sessionId&gt;\tasks`,
    /// found by the session id rather than computed. BUG found live, 2026-11-09 (a running
    /// background test showed no yellow): Claude Code renamed the project folder here from
    /// the encoded project path (the transcript folder's name) to a short hash, such as
    /// `b9f9d413f6befb30`, so the computed path no longer existed. Session ids are unique, so
    /// searching the few project folders finds it under either layout. A found folder is
    /// remembered; a missing one is searched again next time (it appears with the session's
    /// first background command).</summary>
    private static string? FindTasksDir(string sessionId)
    {
        if (TasksDirs.TryGetValue(sessionId, out var known) && Directory.Exists(known)) return known;
        var root = Path.Combine(Path.GetTempPath(), "claude");
        if (!Directory.Exists(root)) return null;
        foreach (var project in Directory.EnumerateDirectories(root))
        {
            var dir = Path.Combine(project, sessionId, "tasks");
            if (!Directory.Exists(dir)) continue;
            TasksDirs[sessionId] = dir;
            return dir;
        }
        return null;
    }

    private static bool IsRunning(string path) => IsHeldForWriting(path) && HasRunnableHolder(path);

    private static readonly TimeSpan HolderCacheFor = TimeSpan.FromSeconds(2);
    private static readonly Dictionary<string, (DateTime At, IReadOnlyList<uint> Pids, bool Runnable)> HolderCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>False only when every process holding the file is known and has all its threads
    /// suspended. When the holders can't be found out, the held file still counts.
    ///
    /// Finding the holders makes Windows walk every open handle on the system (about 55 ms), so
    /// they are remembered and looked up again only once one of them has exited and none of the
    /// rest can run. The caller has just seen that the file is still held.</summary>
    private static bool HasRunnableHolder(string path)
    {
        var known = HolderCache.TryGetValue(path, out var c);
        if (known && DateTime.UtcNow - c.At < HolderCacheFor) return c.Runnable;
        var pids = known ? c.Pids : Array.Empty<uint>();
        var runnable = pids.Any(CanRun);
        if (!runnable && (pids.Count == 0 || !pids.All(IsAlive)))
        {
            pids = FileHolders.Of(path) ?? Array.Empty<uint>();
            runnable = pids.Count == 0 || pids.Any(CanRun);
        }
        HolderCache[path] = (DateTime.UtcNow, pids, runnable);
        return runnable;
    }

    private static bool IsAlive(uint pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool CanRun(uint pid) => IsAlive(pid) && !IsSuspended(pid);

    private static bool IsSuspended(uint pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            var threads = p.Threads;
            if (threads.Count == 0) return false;
            foreach (System.Diagnostics.ProcessThread t in threads)
                if (t.ThreadState != System.Diagnostics.ThreadState.Wait
                    || t.WaitReason != System.Diagnostics.ThreadWaitReason.Suspended) return false;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false; // gone since, or not inspectable: no claim that it is suspended
        }
    }

    private static bool IsHeldForWriting(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return false;
        }
        catch (IOException)
        {
            return true; // sharing violation: a process has it open for writing
        }
        catch
        {
            return false; // gone or inaccessible: not evidence of running work
        }
    }
}
