namespace ClaudeTaskbar;

/// <summary>Claude Code's configuration folder: CLAUDE_CONFIG_DIR when set (documented at
/// code.claude.com/docs/en/env-vars; settings, hooks and transcripts all move with it),
/// else ~/.claude.</summary>
public static class ClaudeDir
{
    public static readonly string Path =
        Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } dir
            ? dir
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
}
