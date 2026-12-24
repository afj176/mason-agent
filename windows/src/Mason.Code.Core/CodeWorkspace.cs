using System.Text;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Mason.Code;

public sealed record CodeFile(string Path, string Content, string Sha256, bool Bom);
public sealed record CodeFiles(string[] Files, bool Truncated)
{
    [System.Text.Json.Serialization.JsonIgnore] public bool RootIsOnlyDirectory { get; init; }
}
public sealed record CodeReplacement(string OldText, string NewText);

internal sealed class CodeWorkspacePathException(string message) : UnauthorizedAccessException(message);
internal sealed class CodeWorkspaceDirectoryException(string message) : DirectoryNotFoundException(message);
internal sealed class CodeStaleEditException(string message) : IOException(message);
internal sealed class CodeSnippetMismatchException(string message) : ArgumentException(message);

/// <summary>Bounded, UTF-8-only repository access. These checks are not an operating-system sandbox.</summary>
public sealed class CodeWorkspace
{
    /// <summary>Reading and editing work on text files up to 2 MiB (docs/design/harness-parity.md §5); read_file pages larger ones.</summary>
    public const int FileLimit = 2 * 1024 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    /// <summary>Scratch folder the retired Windows Auto sandbox made inside a project; a leftover one stays excluded.</summary>
    internal const string SandboxFolder = ".mason-sandbox";
    // Earlier builds named the scratch folder ".dbcowboy-sandbox". Nothing is created there any more, but a leftover one stays excluded so it is never treated as project content.
    internal const string LegacySandboxFolder = ".dbcowboy-sandbox";
    // docs/design/harness-parity.md §1: the only names refused are secrets (Git's internals, private keys, .env files) and
    // Mason's own scratch folders. What listing and search skip comes from the project's ignore files (CodeIgnore).
    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase) { SandboxFolder, LegacySandboxFolder, ".git" };
    readonly StringComparison comparison = StringComparison.OrdinalIgnoreCase;
    public string Root { get; }
    /// <summary>The user trusts this folder (<see cref="CodeTrust"/>), so its instructions may bring in other files with
    /// @path. Left unset, they are named but not read.</summary>
    public bool Trusted { get; set; }
    /// <summary>An @path was left out of <see cref="Instructions(string)"/> because the folder isn't trusted.</summary>
    public bool ImportsLeftOut { get; private set; }
    public CodeWorkspace(string root)
    {
        Root = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root));
        if (!Directory.Exists(Root)) throw new DirectoryNotFoundException("Open an existing workspace folder.");
        CheckLinks(Root);
    }
    static readonly string[] SecretSuffixes = [".pem", ".key", ".pfx", ".p12", ".kdbx", ".keyring"];
    static bool HasSecretSuffix(string name)
    {
        foreach (var suffix in SecretSuffixes)
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    internal static bool Forbidden(string name) => DeviceName(name) || Excluded.Contains(name) || name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase) || name.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase) ||
        HasSecretSuffix(name);
    static bool DeviceName(string name)
    {
        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9';
    }
    internal static void CheckLinks(string path)
    {
        for (string? part = path; part != null; part = Directory.GetParent(part)?.FullName)
        {
            if ((File.Exists(part) || Directory.Exists(part)) && (File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Workspace file tools do not traverse links or junctions: " + part);
            if (File.Exists(part))
            {
                using var file = File.OpenHandle(part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!GetFileInformationByHandle(file.DangerousGetHandle(), out var information)) throw new System.ComponentModel.Win32Exception();
                if (information.Links > 1) throw new UnauthorizedAccessException("Workspace file tools reject files with multiple hard links: " + part);
            }
        }
    }
    [StructLayout(LayoutKind.Sequential)] struct FileInformation { public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Created,Accessed,Written; public uint Volume,SizeHigh,SizeLow,Links,IndexHigh,IndexLow; }
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetFileInformationByHandle(IntPtr file,out FileInformation information);
    /// <summary>Paths small models send for the project: "/", "/workspace", "/workspace/REST", the absolute project folder and
    /// "ABSOLUTE/REST". Returns the workspace-relative form ("." or REST), or null when the path is not one of these.</summary>
    public string? Alias(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1000) return null;
        var p = path.Trim().Replace('\\', '/');
        string? rest = null;
        if (p is "/" or "/workspace" or "/workspace/") rest = ".";
        else if (p.StartsWith("/workspace/", StringComparison.Ordinal)) rest = p["/workspace/".Length..];
        else
        {
            var root = Root.Replace('\\', '/').TrimEnd('/');
            if (p.Equals(root, comparison) || p.Equals(root + "/", comparison)) rest = ".";
            else if (p.StartsWith(root + "/", comparison)) rest = p[(root.Length + 1)..];
        }
        if (rest == null) return null;
        rest = rest.TrimStart('/');
        return rest.Length == 0 ? "." : rest;
    }
    public string Resolve(string relative, bool directory = false)
    {
        relative = Alias(relative) ?? relative;
        string DisplayPath() => JsonSerializer.Serialize(relative is { Length: > 160 } ? relative[..160] + "…" : relative);
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 1000 || System.IO.Path.IsPathRooted(relative) || relative.Contains(':') || relative.Any(char.IsControl))
            throw new CodeWorkspacePathException($"Rejected workspace path {DisplayPath()}. Use a relative workspace path without a drive, stream or device prefix.");
        var segments = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(p => p == ".." || p.TrimEnd(' ', '.') != p && p != "." || Forbidden(p))) throw new CodeWorkspacePathException($"Rejected workspace path {DisplayPath()}. The path is outside the workspace or addresses excluded content.");
        var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(Root, relative));
        if (!full.Equals(Root, comparison) && !full.StartsWith(Root + System.IO.Path.DirectorySeparatorChar, comparison)) throw new CodeWorkspacePathException($"Rejected workspace path {DisplayPath()}. The path is outside the workspace.");
        CheckLinks(full);
        if (directory && !Directory.Exists(full))
        {
            if (!Directory.Exists(Root)) throw new DirectoryNotFoundException("The selected workspace folder is no longer available. Reopen it before continuing.");
            throw new CodeWorkspaceDirectoryException($"Directory {DisplayPath()} was not found inside the selected workspace.");
        }
        return full;
    }
    public string Relative(string full) => System.IO.Path.GetRelativePath(Root, full).Replace('\\', '/');
    internal string ResolveAgentCreate(string relative, bool directory)
    {
        relative = Alias(relative) ?? relative;
        var full = Resolve(relative);
        var parts = relative.Replace('\\', '/').Split('/', 2);
        var first = parts[0];
        if (first == "." || File.Exists(Path.Combine(Root, first)) || Directory.Exists(Path.Combine(Root, first))) return full;
        var name = Path.GetFileName(Root);
        bool echo = first.Equals(name, comparison) && (directory || parts.Length > 1);
        if (!echo && !IsMalformedRoot(first)) return full;
        // A directory call naming only the project itself has nothing left to create; pointing it at "." just invites a no-op repeat.
        if (directory && parts.Length == 1)
            throw new CodeWorkspacePathException("The selected project folder already exists and is open as '.', so there is nothing to create. Create the requested files directly with bare names such as index.html. To deliberately create the literal nested name, prefix the original path with './'.");
        var suggested = parts.Length == 2 ? JsonSerializer.Serialize(parts[1]) : "the intended filename";
        throw new CodeWorkspacePathException($"The selected project is already open as '.'. Use {suggested} here. To deliberately create the literal nested name, prefix the original path with './'.");
    }
    bool IsMalformedRoot(string relative)
    {
        // Some structured decoders spill closing JSON delimiters into a root argument.
        var stem = relative.EndsWith("}},", StringComparison.Ordinal) ? relative[..^3] :
            relative.EndsWith("}}", StringComparison.Ordinal) ? relative[..^2] : null;
        return stem != null && (stem == "." || stem.Equals(Path.GetFileName(Root), comparison));
    }
    public CodeFile Read(string relative)
    {
        var full = Resolve(relative);
        FileStream Open()
        {
            try { return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
            { throw new FileNotFoundException($"Workspace file {JsonSerializer.Serialize(Relative(full))} was not found. Consult the workspace inventory for its relative path.", relative, error); }
        }
        using var input = Open();
        if (input.Length > FileLimit) throw new InvalidDataException($"{Relative(full)} is larger than 2 MiB, so read_file cannot return it whole. Read it in parts with read_file offset=1 limit=200.");
        using var buffer = new MemoryStream(); input.CopyTo(buffer); var bytes = buffer.ToArray();
        if (bytes.Length > FileLimit || bytes.Contains((byte)0)) throw new InvalidDataException("File is too large or is binary.");
        var bom = bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 });
        return new(Relative(full), Utf8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0)), CodeProtocol.Hash(bytes), bom);
    }
    public CodeFiles Files(string relative = ".", int limit = 200) => ListFiles(relative,limit,null);
    CodeFiles ListFiles(string relative,int limit,HashSet<string>? extensions,string? glob=null)
    {
        if (limit is < 1 or > 1000) throw new ArgumentException("List between 1 and 1,000 files.");
        var files = new List<string>(); var queue = new Queue<(string Path, int Depth)>(); queue.Enqueue((Resolve(relative, true), 0));
        var ignore = new CodeIgnore(Root);
        int inspected = 0;
        bool hasDirectory = false, clippedDepth = false;
        while (queue.Count > 0)
        {
            var (directory, depth) = queue.Dequeue();
            // Recheck queued folders before descent. Directory enumeration already supplies each entry's attributes.
            if (depth > 0 && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            var prefix = Relative(directory);
            prefix = prefix == "." ? "" : prefix + "/";
            var entries = new System.IO.Enumeration.FileSystemEnumerable<(string Name, FileAttributes Attributes)>(
                directory, (ref System.IO.Enumeration.FileSystemEntry entry) => (entry.FileName.ToString(), entry.Attributes),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
            foreach (var (name, info) in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (++inspected > (extensions==null?8000:60000)) return new(files.ToArray(), true);
                if (Forbidden(name) || (info & FileAttributes.ReparsePoint) != 0) continue;
                var item = prefix + name;
                if (ignore.IgnoredHere(item, (info & FileAttributes.Directory) != 0)) continue;
                if ((info & FileAttributes.Directory) != 0)
                {
                    hasDirectory = true;
                    if (depth < 12) queue.Enqueue((Path.Combine(directory, name), depth + 1));
                    else clippedDepth = true;
                    continue;
                }
                if(extensions!=null && !extensions.Contains(Path.GetExtension(name))) continue;
                if(glob!=null && !CodeGlob.Match(glob,item)) continue;
                if (files.Count == limit) return new(files.ToArray(), true);
                files.Add(item);
            }
        }
        return new(files.ToArray(), clippedDepth) { RootIsOnlyDirectory = relative == "." && !hasDirectory };
    }
    internal object ListForAgent(string relative, int limit, string? glob = null)
    {
        try { return ListFiles(relative, limit, null, string.IsNullOrWhiteSpace(glob) ? null : glob); }
        catch (CodeWorkspaceDirectoryException) when (IsMalformedRoot(relative) && !File.Exists(Resolve(relative)))
        {
            var root = Files(".", limit);
            return new { root.Files, root.Truncated, requested_path = relative, path = "." };
        }
    }
    public object Search(string query, string relative = ".")
    {
        using var search=new CodeRepositorySearch(this);
        var lines=search.Grep(new CodeGrep(query,relative),0,60,out int matched,default);
        var matches=lines.Select(hit=>new{path=hit.Path,line=hit.Line,text=hit.Text}).ToList();
        return new{matches,truncated=matched>=60,skipped=0};
    }
    /// <summary>Instructions in folders below the project root that apply to a path. The user's and root files are already in the system prompt.</summary>
    public string NestedInstructions(string relative) => Instructions(relative, includeRoot: false);
    public string Instructions(string relative = "AGENTS.md") => Instructions(relative, includeRoot: true);
    // docs/design/harness-parity.md §4: layered AGENTS.md / CLAUDE.md (CodeInstructions); too long is clipped, never an error.
    string Instructions(string relative, bool includeRoot)
    {
        var imports = new CodeImports(Root, Trusted);
        // Read either way, so a deeper folder's file never repeats what the system prompt has already.
        var head = CodeInstructions.Context(Root, imports);
        var tail = CodeInstructions.ForPath(Root, Relative(Resolve(relative)), imports);
        ImportsLeftOut |= imports.LeftOut;
        if (!includeRoot) return tail;
        return head.Length == 0 ? tail : tail.Length == 0 ? head : head + "\n\n" + tail;
    }
    internal static byte[] Bytes(string content, bool bom)
    {
        var bytes = Utf8.GetBytes(content); if (bytes.Length > FileLimit || content.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n' or '\f'))) throw new InvalidDataException("Edits require UTF-8 text up to 2 MiB without unexpected control characters.");
        return bom ? new byte[] { 239, 187, 191 }.Concat(bytes).ToArray() : bytes;
    }
    /// <summary>The bytes of a text that was read from a file, whatever it holds.</summary>
    internal static byte[] TextBytes(string text, bool bom) => [.. bom ? new byte[] { 239, 187, 191 } : [], .. Encoding.UTF8.GetBytes(text)];
    public CodeFile Edit(string relative, string expected, string oldText, string newText, Action<CodeFile, string> beforeWrite)
        => ApplyEdits(relative, expected, [new(oldText, newText)], beforeWrite);
    public CodeFile ApplyEdits(string relative, string expected, IReadOnlyList<CodeReplacement> edits, Action<CodeFile, string> beforeWrite,Action<CodeFile,string>? onCommit=null)
    {
        var file = Read(relative);
        if (!file.Sha256.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new CodeStaleEditException(StaleMessage(file));
        if (edits.Count is < 1 or > 32) throw new ArgumentException("Apply 1–32 replacements per file.");
        var regions = new List<(int At, CodeReplacement Edit)>();
        // Models write "\n" line endings, but Windows checkouts are often CRLF. When a replacement only fails
        // because of that, match it in the file's own line endings and write the new text the same way.
        static string Crlf(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        bool crlfFile = file.Content.Contains("\r\n", StringComparison.Ordinal);
        edits = edits.Select(edit =>
            crlfFile && edit.OldText.Contains('\n') && !edit.OldText.Contains('\r') && file.Content.IndexOf(edit.OldText, StringComparison.Ordinal) < 0
                ? new CodeReplacement(Crlf(edit.OldText), Crlf(edit.NewText)) : edit).ToArray();
        foreach (var edit in edits)
        {
            int at = file.Content.IndexOf(edit.OldText, StringComparison.Ordinal);
            if (edit.OldText.Length == 0 && (file.Content.Length > 0 || edits.Count > 1))
                throw new CodeSnippetMismatchException($"old_text is empty, but {file.Path} is not. Copy the exact text to replace from the file.");
            if (at < 0) throw new CodeSnippetMismatchException(NotFoundMessage(file.Path, edit.OldText));
            if (edit.OldText.Length > 0 && Occurrences(file.Content, edit.OldText) is > 1 and var places)
                throw new CodeSnippetMismatchException($"old_text matches {places} places in {file.Path}. Include more of the surrounding lines so it matches exactly one place.");
            regions.Add((at, edit));
        }
        regions.Sort((a, b) => a.At.CompareTo(b.At));
        for (int i = 1; i < regions.Count; i++) if (regions[i].At < regions[i - 1].At + regions[i - 1].Edit.OldText.Length) throw new ArgumentException("Replacements overlap. Nothing was written.");
        var content = file.Content;
        foreach (var region in regions.AsEnumerable().Reverse()) content = content[..region.At] + region.Edit.NewText + content[(region.At + region.Edit.OldText.Length)..];
        if(content==file.Content)throw new InvalidDataException("The requested edit makes no change. Inspect the file and provide a different implementation or verify it; do not repeat this edit.");
        var bytes = Bytes(content, file.Bom);
        beforeWrite(file, content);
        var path = Resolve(relative);
        // Hold the file without write/delete sharing while verifying and replacing its bytes.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        using var current = new MemoryStream(); stream.CopyTo(current);
        if (CodeProtocol.Hash(current.ToArray()) != file.Sha256) throw new CodeStaleEditException(CodeEdits.ChangedWhileWaiting(file.Path, null, null));
        onCommit?.Invoke(file,content);
        // The room for a longer text is taken first, so on a full disk the file stays as it was.
        if (bytes.Length > stream.Length) stream.SetLength(bytes.Length);
        stream.Position = 0; stream.Write(bytes); stream.SetLength(bytes.Length); stream.Flush(true);
        return new(file.Path, content, CodeProtocol.Hash(bytes), file.Bom);
    }
    static int Occurrences(string text, string part)
    {
        int count = 0;
        for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) count++;
        return count;
    }
    /// <summary>True when every nonblank line of a snippet starts with a line number such as "12\t" or "12: ", copied from a numbered read.</summary>
    internal static bool LineNumbered(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n').Where(l => l.Trim().Length > 0).ToArray();
        return lines.Length > 0 && lines.All(l => System.Text.RegularExpressions.Regex.IsMatch(l, @"^\s*\d+(?:\t|: |\s*\|\s)"));
    }
    internal static string NotFoundMessage(string path, string oldText) => LineNumbered(oldText)
        ? $"old_text was not found in {path}: old_text starts with line numbers from read_file; copy the text without them."
        : $"old_text was not found in {path}. Read the file again and copy the exact text to replace, including spaces and line breaks.";
    internal static string StaleMessage(CodeFile current) =>
        $"{current.Path} changed since you read it, so expected_sha256 no longer matches. Its current sha256 is {current.Sha256}. Read it again before editing; nothing was overwritten.";
    public string CreateDirectory(string relative) => CreateDirectory(relative, out _);

    internal string CreateDirectory(string relative, out bool created)
    {
        var path = Resolve(relative);
        if (File.Exists(path)) throw new IOException("A file already occupies that path.");
        created = !Directory.Exists(path);
        if (created) Directory.CreateDirectory(path);
        CheckLinks(path);
        return Relative(path);
    }
    public CodeFile Create(string relative, string content,Action? onCommit=null)
    {
        var path = Resolve(relative); var parent = System.IO.Path.GetDirectoryName(path)!;
        // Missing parent folders inside the workspace are created, as macOS and Linux write_file do. Resolve has already
        // refused excluded names, links and anything outside the workspace.
        if (!Directory.Exists(parent)) { Directory.CreateDirectory(parent); CheckLinks(parent); }
        if (File.Exists(path))
            throw new IOException($"File {JsonSerializer.Serialize(Relative(path))} already exists. Its contents were preserved. If the file still needs changes, use read_file and edit the current version. Otherwise continue or finish the request.");
        var bytes = Bytes(content, false);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); onCommit?.Invoke();output.Write(bytes); output.Flush(true);
        return new(Relative(path), content, CodeProtocol.Hash(bytes), false);
    }
    public void Restore(CodeChange change)
    {
        var current = Read(change.Path);
        if (change.Restored || current.Sha256 != change.AfterHash) throw new IOException("The file no longer matches this session's last edit. Restore it manually to preserve later changes.");
        if (change.Before == null) throw new InvalidOperationException("New-file removal is manual in this release. Open the file in your editor.");
        Edit(change.Path, current.Sha256, current.Content, change.Before, (_, _) => { }); change.Restored = true;
    }
}
