using System.Diagnostics;

namespace ClaudeTaskbar;

/// <summary>
/// Opens one Codex thread in VS Code through the Codex extension's URI handler. Read from the
/// installed extension (openai.chatgpt 26.1215.22330, extension.js, 2026-12-18): it registers a
/// URI handler that navigates its webview to the link's path plus query, and its own tab
/// resources are `openai-codex://route/local/&lt;thread id&gt;`, so `vscode://openai.chatgpt/local/&lt;id&gt;`
/// is the same route. VS Code delivers the link to its most recently focused window, so the
/// caller focuses the thread's own window first (TaskbarWindow.QueueTabLink). No `windowId` is
/// added: the handler would pass it on into the route's query.
/// </summary>
public static class CodexTabLink
{
    public static void Open(string threadId)
    {
        // Ids are UUIDs; accept nothing else rather than build a URI from unexpected input.
        if (!Guid.TryParse(threadId, out var id)) return;
        try
        {
            Process.Start(new ProcessStartInfo($"vscode://openai.chatgpt/local/{id:D}") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex)
        {
            DiagLog.Write($"codex tab link: failed to open {id:D}: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
