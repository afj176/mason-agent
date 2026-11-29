using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

public sealed record TestMarker(string File, string? Contains = null, string? Lacks = null);

/// <summary>One row of the shared test framework catalog (shared/test-proof/frameworks.json).</summary>
public sealed record TestFramework(string Key, string Name, string Language, string Group, TestMarker[] Markers, string[] Tests,
    string[] Program, string Command, string Report, string Reader)
{
    public string[]? BuildDirs { get; init; }
    public bool Exclusive { get; init; }
}

/// <summary>A framework found in a folder of the project, with the program that runs it.</summary>
public sealed record TestSuite(TestFramework Framework, string Folder, string Program, string? BuildDir)
{
    /// <summary>The folder relative to the project root, with forward slashes; "" for the root.</summary>
    public string Relative { get; init; } = "";
    /// <summary>The program came from the PATH rather than the project. A sandbox that brings its own copies of runtimes
    /// (Windows Auto) calls it by name.</summary>
    public bool OnPath { get; init; }
    public string Label => Framework.Name + (Relative.Length > 0 ? " in " + Relative : "");
}

/// <summary>
/// Finds the project's test suites from its own files (docs/design/test-proof.md §1). Nothing is configured: a row
/// matches a folder when one of its marker files is there and its program can be found.
/// </summary>
public static class CodeTestFrameworks
{
    public const int MaxSuites = 4;
    const int MaxDepth = 3;
    static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
    { "node_modules", ".git", ".hg", ".svn", "vendor", ".venv", "venv", "target", "build", "dist", "bin", "obj", "out", ".gradle", ".idea", ".vs",
      "__pycache__", ".mason-sandbox", ".mason", ".cache", ".tox", ".nox", ".pytest_cache", "_build", "deps", ".dart_tool", ".build", "zig-cache", ".zig-cache", "dist-newstyle", ".stack-work" };

    static TestFramework[]? catalog;
    public static TestFramework[] Catalog => catalog ??= Load();

    static TestFramework[] Load()
    {
        using var stream = typeof(CodeTestFrameworks).Assembly.GetManifestResourceStream("Mason.Code.TestFrameworks.json")
            ?? throw new InvalidOperationException("The test framework catalog is missing from this build.");
        return Parse(new StreamReader(stream).ReadToEnd());
    }

    public static TestFramework[] Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var rows = new List<TestFramework>();
        foreach (var e in document.RootElement.GetProperty("frameworks").EnumerateArray())
        {
            string S(string name) => e.GetProperty(name).GetString() ?? "";
            string[] A(string name) => e.TryGetProperty(name, out var p) ? p.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
            var markers = e.GetProperty("markers").EnumerateArray().Select(m => new TestMarker(m.GetProperty("file").GetString()!,
                m.TryGetProperty("contains", out var c) ? c.GetString() : null, m.TryGetProperty("lacks", out var l) ? l.GetString() : null)).ToArray();
            rows.Add(new(S("key"), S("name"), S("language"), S("group"), markers, A("tests"), A("program"), S("command"), S("report"), S("reader"))
            {
                BuildDirs = e.TryGetProperty("buildDirs", out _) ? A("buildDirs") : null,
                Exclusive = e.TryGetProperty("exclusive", out var x) && x.GetBoolean()
            });
        }
        return rows.ToArray();
    }

    /// <summary>The suites that cover <paramref name="changed"/> (paths relative to the root). Each changed file belongs to
    /// the suites of the deepest folder that has any.</summary>
    /// <param name="find">Finds a row's program in a folder; tests pass their own so detection does not depend on what is installed.</param>
    public static List<TestSuite> Detect(string root, IEnumerable<string> changed, Func<string, bool>? hasWorkflow = null, Func<TestFramework, string, string?>? find = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var byFolder = new Dictionary<string, List<TestSuite>>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Folders(root))
        {
            var found = new List<TestSuite>();
            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Groups a parent folder already runs: a nested folder of the same kind counts only with its own project file
            // (a nested package.json), not because it holds test files (a pytest project's tests/ folder).
            var inherited = byFolder.Where(p => folder.StartsWith(p.Key + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .SelectMany(p => p.Value).Select(s => s.Framework.Group).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var framework in Catalog)
            {
                if (groups.Contains(framework.Group)) continue;
                var markers = inherited.Contains(framework.Group) ? framework.Markers.Where(m => !IsTestPattern(framework, m.File)) : framework.Markers;
                if (!markers.Any(m => Matches(folder, m))) continue;
                var program = find != null ? find(framework, folder) : FindProgram(framework, folder, hasWorkflow);
                if (program == null) continue;
                string? build = null;
                if (framework.BuildDirs is { Length: > 0 } dirs)
                {
                    build = dirs.Select(d => Path.Combine(folder, d)).FirstOrDefault(Directory.Exists);
                    if (build == null) continue;
                }
                var relative = folder.Equals(root, StringComparison.OrdinalIgnoreCase) ? "" : Path.GetRelativePath(root, folder).Replace('\\', '/');
                var first = program.StartsWith('"') ? program[1..program.IndexOf('"', 1)] : program.Split(' ')[0];
                bool onPath = !program.StartsWith("workflow:", StringComparison.Ordinal) && Path.IsPathFullyQualified(first) &&
                    !Path.GetFullPath(first).StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                var suite = new TestSuite(framework, folder, program, build) { Relative = relative, OnPath = onPath };
                if (framework.Exclusive) { found = [suite]; break; }
                found.Add(suite); groups.Add(framework.Group);
            }
            if (found.Count > 0) byFolder[folder] = found;
        }
        var chosen = new List<TestSuite>();
        foreach (var path in changed)
        {
            var full = Path.GetFullPath(Path.Combine(root, path));
            var owner = byFolder.Keys.Where(f => full.Equals(f, StringComparison.OrdinalIgnoreCase) || full.StartsWith(f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.Length).FirstOrDefault();
            if (owner == null) continue;
            foreach (var suite in byFolder[owner]) if (!chosen.Contains(suite)) chosen.Add(suite);
        }
        return chosen.Take(MaxSuites).ToList();
    }

    /// <summary>The root and its folders up to three levels down, skipping dependency, build and tool folders.</summary>
    static IEnumerable<string> Folders(string root)
    {
        var pending = new Queue<(string Path, int Depth)>(); pending.Enqueue((root, 0));
        while (pending.Count > 0)
        {
            var (folder, depth) = pending.Dequeue();
            yield return folder;
            if (depth >= MaxDepth) continue;
            string[] children;
            try { children = Directory.GetDirectories(folder); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var child in children.Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(child);
                if (Skipped.Contains(name) || name.StartsWith('.')) continue;
                try { if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue; } catch (IOException) { continue; }
                pending.Enqueue((child, depth + 1));
            }
        }
    }

    /// <summary>A marker that names test files (<c>test_*.py</c>, <c>spec/*_spec.lua</c>) rather than a project file.</summary>
    static bool IsTestPattern(TestFramework framework, string marker) => framework.Tests.Any(t => GlobRegex(t).IsMatch(marker));

    static bool Matches(string folder, TestMarker marker)
    {
        foreach (var file in Glob(folder, marker.File))
        {
            if (marker.Contains == null && marker.Lacks == null) return true;
            string text;
            try { var info = new FileInfo(file); if (info.Length > 2_000_000) continue; text = File.ReadAllText(file).Replace("\r\n", "\n"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (marker.Contains != null && !text.Contains(marker.Contains, StringComparison.Ordinal)) continue;
            if (marker.Lacks != null && text.Contains(marker.Lacks, StringComparison.Ordinal)) continue;
            return true;
        }
        return false;
    }

    /// <summary>Files under <paramref name="folder"/> matching a relative glob (<c>*</c>, <c>?</c>, <c>**/</c>), at most three levels
    /// down and never inside skipped folders.</summary>
    public static IEnumerable<string> Glob(string folder, string pattern)
    {
        var regex = GlobRegex(pattern);
        int depth = pattern.Contains("**") ? MaxDepth : pattern.Count(c => c == '/');
        var pending = new Stack<(string Path, int Depth)>(); pending.Push((folder, 0));
        while (pending.Count > 0)
        {
            var (current, level) = pending.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(current); dirs = level < depth ? Directory.GetDirectories(current) : []; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files.Order(StringComparer.OrdinalIgnoreCase))
                if (regex.IsMatch(Path.GetRelativePath(folder, file).Replace('\\', '/'))) yield return file;
            foreach (var dir in dirs) if (!Skipped.Contains(Path.GetFileName(dir))) pending.Push((dir, level + 1));
        }
    }

    public static Regex GlobRegex(string pattern)
    {
        var sb = new System.Text.StringBuilder("^");
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '*' && i + 1 < pattern.Length && pattern[i + 1] == '*')
            {
                bool slash = i + 2 < pattern.Length && pattern[i + 2] == '/';
                sb.Append(slash ? "(?:.*/)?" : ".*"); i += slash ? 2 : 1;
            }
            else if (c == '*') sb.Append("[^/]*");
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        return new Regex(sb.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>Whether a changed file (relative to the project root) is one of the suite's test files.</summary>
    public static bool IsTestFile(TestSuite suite, string root, string path)
    {
        var full = Path.GetFullPath(Path.Combine(root, path));
        if (!full.StartsWith(Path.TrimEndingDirectorySeparator(suite.Folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        var relative = Path.GetRelativePath(suite.Folder, full).Replace('\\', '/');
        return suite.Framework.Tests.Any(t => GlobRegex(t).IsMatch(relative));
    }

    /// <summary>The first of the row's programs that exists: a relative path in the suite folder, or a name on the PATH.
    /// On Windows, <c>…/bin/name</c> also tries <c>…/Scripts/name.exe</c>, and each name tries .exe, .cmd and .bat.</summary>
    public static string? FindProgram(TestFramework framework, string folder, Func<string, bool>? hasWorkflow = null)
    {
        foreach (var alternative in framework.Program)
        {
            if (alternative.StartsWith("workflow:", StringComparison.Ordinal))
            {
                if (hasWorkflow?.Invoke(alternative["workflow:".Length..]) == true) return alternative;
                continue;
            }
            var words = alternative.Split(' ', 2);
            var first = words[0];
            string? found = first.Contains('/') ? Local(folder, first) : OnPath(first);
            if (found == null) continue;
            var quoted = found.Contains(' ') ? "\"" + found + "\"" : found;
            return words.Length > 1 ? quoted + " " + words[1] : quoted;
        }
        return null;
    }

    static readonly string[] Extensions = OperatingSystem.IsWindows() ? ["", ".exe", ".cmd", ".bat"] : [""];

    static string? Local(string folder, string relative)
    {
        var candidates = new List<string> { relative.StartsWith("./", StringComparison.Ordinal) ? relative[2..] : relative };
        if (OperatingSystem.IsWindows())
        {
            var m = Regex.Match(relative, @"^(?<dir>.*)/bin/(?<name>[^/]+)$");
            if (m.Success) candidates.Add(m.Groups["dir"].Value + "/Scripts/" + m.Groups["name"].Value);
        }
        foreach (var candidate in candidates)
            foreach (var extension in Extensions)
            {
                var full = Path.GetFullPath(Path.Combine(folder, candidate + extension));
                if (File.Exists(full)) return full;
            }
        return null;
    }

    static string? OnPath(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var trimmed = directory.Trim('"');
            if (!Path.IsPathFullyQualified(trimmed)) continue;
            // The WindowsApps "python" is a store shortcut that runs nothing when Python is not installed.
            if (OperatingSystem.IsWindows() && trimmed.Contains(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var extension in Extensions)
            {
                var full = Path.Combine(trimmed, name + extension);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }
}
