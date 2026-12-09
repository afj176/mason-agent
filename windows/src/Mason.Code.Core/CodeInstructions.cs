using System.Text;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>Project instructions (docs/design/harness-parity.md §4), layered as in Codex and Claude Code: the user's file
/// (~/.mason/AGENTS.md, also ~/.codex/AGENTS.md and ~/.claude/CLAUDE.md), then the repository root, then each folder down
/// to the file being worked on. AGENTS.md and CLAUDE.md count the same, CLAUDE.local.md is read too, @path imports are
/// followed one level, and too long is clipped with a note, never an error. The same names and words as Linux
/// (linux/core/instructions.cpp).</summary>
public static partial class CodeInstructions
{
    public const int FileLimit = 16 * 1024, TotalLimit = 48 * 1024;
    /// <summary>The names read in each folder, in order.</summary>
    public static readonly string[] Names = ["AGENTS.md", "CLAUDE.md", "CLAUDE.local.md"];
    /// <summary>The user's home folder, where ~/.mason, ~/.codex and ~/.claude are. Checks point it at a folder of their own.</summary>
    public static string Home { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static readonly StringComparison Same = StringComparison.OrdinalIgnoreCase;

    static string Clip(string text, int limit, string name)
    {
        if (Encoding.UTF8.GetByteCount(text) <= limit) return text;
        // A prefix that fits the limit in UTF-8 bytes, never splitting a character.
        int length = Math.Min(text.Length, limit);
        while (length > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, length)) > limit) length--;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "\n[" + name + " was clipped: it is longer than " + limit / 1024 + " KB.]";
    }

    static string ReadText(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.Directory)) return "";
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[(int)Math.Min(stream.Length, 4L * FileLimit)];
            int read = 0, n;
            while (read < bytes.Length && (n = stream.Read(bytes, read, bytes.Length - read)) > 0) read += n;
            var text = new UTF8Encoding(false, false).GetString(bytes, 0, read);
            return text.Length > 0 && text[0] == '﻿' ? text[1..] : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return ""; }
    }

    /// <summary>The folders from top down to bottom (both included), when bottom is inside top; else bottom alone.</summary>
    static List<string> Chain(string top, string bottom)
    {
        var folders = new List<string>();
        string? at = Path.TrimEndingDirectorySeparator(bottom); top = Path.TrimEndingDirectorySeparator(top);
        while (at != null)
        {
            folders.Insert(0, at);
            if (at.Equals(top, Same)) break;
            at = Path.GetDirectoryName(at);
        }
        return folders.Count > 0 && folders[0].Equals(top, Same) ? folders : [bottom];
    }

    /// <summary>The repository root above a project: the nearest folder with .git, or the project itself.</summary>
    public static string RepositoryRoot(string project)
    {
        for (string? at = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)); at != null; at = Path.GetDirectoryName(at))
            if (Directory.Exists(Path.Combine(at, ".git")) || File.Exists(Path.Combine(at, ".git"))) return at;
        return Path.GetFullPath(project);
    }

    static string Key(string file) { try { return Path.GetFullPath(file).ToLowerInvariant(); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return file; } }

    static void AddFolder(string folder, ISet<string> seen, StringBuilder output, string label)
    {
        foreach (var name in Names)
        {
            var file = Path.Combine(folder, name);
            var key = Key(file);
            if (seen.Contains(key)) continue;
            var text = ReadWithImports(file).Trim();
            if (text.Length == 0) continue;
            seen.Add(key);
            output.Append("\n\n## ").Append(label.Length == 0 ? file : label + "/" + name).Append('\n').Append(text);
        }
    }

    [GeneratedRegex(@"(^|\s)@((?:~/|\.{0,2}/)?[A-Za-z0-9_\-./]+[A-Za-z0-9_\-])")] private static partial Regex Import();

    /// <summary>One file's text with its @path imports (one level) put in, clipped to FileLimit.</summary>
    public static string ReadWithImports(string file)
    {
        var text = ReadText(file);
        if (text.Length == 0) return "";
        // "@path" at the start of a line or after a space, outside code fences: the file is put in its place (one level).
        var output = new StringBuilder(); bool fenced = false;
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.Trim().StartsWith("```", StringComparison.Ordinal)) fenced = !fenced;
            output.Append(line).Append('\n');
            if (fenced) continue;
            foreach (Match match in Import().Matches(line))
            {
                var target = match.Groups[2].Value;
                if (!target.Contains('/') && !target.Contains('.')) continue; // an @mention, not a path
                string path;
                try
                {
                    path = target.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(Home, target[2..])
                        : target.StartsWith('/') ? target : Path.Combine(Path.GetDirectoryName(file)!, target);
                }
                catch (ArgumentException) { continue; }
                var imported = ReadText(path).Trim();
                if (imported.Length > 0) output.Append("\n[").Append(target).Append("]\n").Append(Clip(imported, FileLimit, target)).Append('\n');
            }
        }
        return Clip(output.ToString(), FileLimit, Path.GetFileName(file));
    }

    /// <summary>The instructions for a session in project: the user's files, then every folder from the repository root
    /// down to the project. Each file read is added to seen.</summary>
    public static string Context(string project, ISet<string>? seen = null)
    {
        seen ??= new HashSet<string>(StringComparer.Ordinal);
        var output = new StringBuilder();
        foreach (var relative in new[] { ".mason/AGENTS.md", ".codex/AGENTS.md", ".claude/CLAUDE.md" })
        {
            var file = Path.Combine(Home, relative.Replace('/', Path.DirectorySeparatorChar));
            var key = Key(file);
            if (seen.Contains(key)) continue;
            var text = ReadWithImports(file).Trim();
            if (text.Length == 0) continue;
            seen.Add(key);
            output.Append("\n\n## ~/").Append(relative).Append('\n').Append(text);
        }
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        foreach (var folder in Chain(RepositoryRoot(root), root))
            AddFolder(folder, seen, output, folder.Equals(root, Same) ? "." : Path.GetRelativePath(root, folder).Replace('\\', '/'));
        if (output.Length == 0) return "";
        return Clip("Project instructions (from AGENTS.md and CLAUDE.md files; deeper folders add to and override earlier ones):" + output, TotalLimit, "The project instructions");
    }

    /// <summary>The instructions in folders between the project and a project-relative path that seen does not hold yet.
    /// Empty when there are none.</summary>
    public static string ForPath(string project, string relative, ISet<string> seen)
    {
        if (string.IsNullOrEmpty(relative) || relative == ".") return "";
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var folder = Directory.Exists(full) ? full : Path.GetDirectoryName(full) ?? root;
        var output = new StringBuilder();
        foreach (var each in Chain(root, folder))
        {
            if (each.Equals(root, Same) || !each.StartsWith(root + Path.DirectorySeparatorChar, Same)) continue;
            AddFolder(each, seen, output, Path.GetRelativePath(root, each).Replace('\\', '/'));
        }
        if (output.Length == 0) return "";
        return Clip("[Instructions for this folder, from its AGENTS.md / CLAUDE.md:" + output + "]", TotalLimit, "These instructions");
    }
}
