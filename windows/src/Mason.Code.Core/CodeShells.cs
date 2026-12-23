namespace Mason.Code;

public enum CodeShellKind { Direct, GitBash, PowerShell, CommandPrompt, Recommended }
public sealed record CodeShellCommand(string Executable, string[] Arguments);

/// <summary>Explicit shell selection. This is command routing, not process isolation.</summary>
public static class CodeShells
{
    public static string Name(CodeShellKind kind) => kind switch
    {
        CodeShellKind.GitBash => "Git Bash", CodeShellKind.PowerShell => "PowerShell",
        CodeShellKind.CommandPrompt => "Command Prompt", CodeShellKind.Recommended => "Recommended", _ => "Executables only (advanced)"
    };
    public static string? Find(CodeShellKind kind)
    {
        if(kind==CodeShellKind.Recommended)return Find(Recommended());
        if (kind == CodeShellKind.Direct) return null;
        var candidates = new List<string>();
        if (kind == CodeShellKind.GitBash)
        {
            foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") })
                if (!string.IsNullOrWhiteSpace(folder)) candidates.Add(Path.Combine(folder, "Git", "bin", "bash.exe"));
            foreach (var folder in SearchPath())
                if (File.Exists(Path.Combine(folder, "git.exe"))) candidates.Add(Path.GetFullPath(Path.Combine(folder, "..", "bin", "bash.exe")));
        }
        else if (kind == CodeShellKind.PowerShell)
        {
            if (PowerShell7() is { } seven) candidates.Add(seven);
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"));
        }
        else if (kind == CodeShellKind.CommandPrompt) candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }
    /// <summary>PowerShell 7, an installed one before a Store one (a Store app is started through an execution alias).</summary>
    public static string? PowerShell7()
    {
        var found = SearchPath().Select(p => Path.Combine(p, "pwsh.exe")).Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe")).Where(File.Exists).ToList();
        return found.FirstOrDefault(p => !AppAlias(p)) ?? found.FirstOrDefault();
    }
    /// <summary>A packaged app's execution alias: a reparse point that is not a link to a file.</summary>
    static bool AppAlias(string path)
    {
        try { var file = new FileInfo(path); return file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.LinkTarget == null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
    static IEnumerable<string> SearchPath() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(p => p.Trim('"')).Where(Path.IsPathFullyQualified);
    public static CodeShellKind Recommended()=>Find(CodeShellKind.GitBash)!=null?CodeShellKind.GitBash:CodeShellKind.CommandPrompt;
    public static CodeShellKind Effective(CodeSession session)=>session.Shell==CodeShellKind.Recommended?Recommended():session.Shell;
    public static string? Unavailable(CodeSession session)
    {
        var kind=Effective(session);
        if(kind==CodeShellKind.Direct)return null;
        var path=session.Shell==CodeShellKind.Recommended?Find(kind):session.ShellExecutable;
        return path==null||!File.Exists(path)?Name(kind)+" is not installed or its saved executable is unavailable.":null;
    }
    public static CodeShellCommand Command(CodeSession session, string script)
    {
        if (string.IsNullOrWhiteSpace(script) || script.Length > 8000 || script.Contains('\0')) throw new ArgumentException("Use a shell command of 1–8,000 characters.");
        if (session.Shell == CodeShellKind.Direct) throw new InvalidOperationException("Shell commands are disabled in Executables only. Select Recommended in Environment.");
        if(Unavailable(session) is {} reason)throw new InvalidOperationException(reason);
        var kind=Effective(session);
        var executable = session.Shell==CodeShellKind.Recommended?Find(kind):session.ShellExecutable;
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable) || !File.Exists(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The selected shell is unavailable. Select an installed shell again; no fallback shell was substituted.");
        var arguments = kind switch
        {
            CodeShellKind.GitBash => new[] { "--noprofile", "--norc", "-c", ForBash(script) },
            CodeShellKind.PowerShell => new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script },
            CodeShellKind.CommandPrompt => new[] { "/d", "/s", "/c", script },
            _ => throw new ArgumentException("Unsupported shell selection.")
        };
        return new(Path.GetFullPath(executable), arguments);
    }
    /// <summary>Git Bash undoes its command line with rules of its own: it halves backslashes, also those that stand before no
    /// quote, and reads a script that starts with a drive letter differently. Doubled backslashes and a blank in front bring
    /// the script to bash as it was written, which the saved rules rely on (docs/design/review-fixes.md §1).</summary>
    internal static string ForBash(string script)
    {
        var sent = new System.Text.StringBuilder(" ", script.Length + 16); int backslashes = 0;
        foreach (var c in script)
        {
            if (c == '\\') { backslashes++; continue; }
            // Before a quote CodeCommand.CommandLine doubles them itself.
            sent.Append('\\', c == '"' ? backslashes : backslashes * 2).Append(c); backslashes = 0;
        }
        return sent.Append('\\', backslashes).ToString();
    }
    /// <summary>How the saved rules read a command of this session.</summary>
    public static CodeRuleShell Reads(CodeSession session) => Effective(session) switch
    {
        CodeShellKind.GitBash => CodeRuleShell.Posix, CodeShellKind.PowerShell => CodeRuleShell.PowerShell,
        CodeShellKind.CommandPrompt => CodeRuleShell.CommandPrompt, _ => CodeRuleShell.Unknown
    };
    /// <summary>How the saved rules read what is typed into a program: null when it is not a shell.</summary>
    public static CodeRuleShell? Reads(string executable) => Path.GetFileNameWithoutExtension(executable).ToLowerInvariant() switch
    {
        "bash" or "sh" or "zsh" or "dash" or "ksh" or "wsl" => CodeRuleShell.Posix, "powershell" or "pwsh" => CodeRuleShell.PowerShell,
        "cmd" => CodeRuleShell.CommandPrompt, _ => null
    };
    public static string Describe(CodeSession session) => "Operating system: Windows. Selected shell: " + Name(Effective(session)) +
        (session.Shell == CodeShellKind.Direct ? ". No shell: run_command runs one program with its arguments, without pipes, redirection or chains. Use list_files for inventory." :
        ". Executable: " + (session.Shell==CodeShellKind.Recommended?Find(Effective(session)):session.ShellExecutable) + ". run_command runs each command line in it: use " + (Effective(session) == CodeShellKind.GitBash ? "Bash" : Effective(session) == CodeShellKind.PowerShell ? "PowerShell" : "cmd.exe") + " syntax. Commands are noninteractive and start in the requested workspace directory. Shell startup profiles are disabled.")+
        (Effective(session)==CodeShellKind.GitBash?" From Python or Node, pass bash.exe's full path to subprocess APIs; a bare bash can start Windows' WSL launcher before PATH.":"");
}
