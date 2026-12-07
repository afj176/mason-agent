namespace Mason.Code;

/// <summary>
/// The three suggestions under the new-session request box. They name a real file of the project: "Explain this
/// project", "Find bugs in index.html", "Add a dark mode" for a site; for other code "Find bugs in &lt;main file&gt;" and
/// "Add tests for &lt;main file&gt;"; "Find likely bugs" and "Add tests for the main code" when no file stands out.
/// The same rules and words as linux/core/workspace.cpp starter_suggestions() and the macOS app.
/// </summary>
public static class CodeStarters
{
    // The file a project usually starts from, by common name; else the first source file at the top or in src.
    static readonly string[] Entries = ["main.py", "app.py", "src/main.py", "src/main.rs", "src/lib.rs", "main.go", "cmd/main.go", "src/index.ts", "src/index.js", "index.js", "index.ts",
        "src/main.ts", "src/main.js", "src/App.tsx", "src/App.jsx", "src/main.cpp", "main.cpp", "src/main.c", "main.c", "Program.cs", "src/Program.cs", "main.swift",
        "Sources/main.swift", "src/main/java/Main.java", "main.rb", "index.php", "src/index.html", "public/index.html"];
    static readonly HashSet<string> Code = new(StringComparer.Ordinal) { ".py", ".rs", ".go", ".ts", ".tsx", ".js", ".jsx", ".cpp", ".cc", ".c", ".h", ".hpp", ".cs", ".swift", ".java", ".kt", ".rb", ".php", ".html" };

    public static IReadOnlyList<string> For(string? project)
    {
        bool Has(string relative) { try { return !string.IsNullOrEmpty(project) && File.Exists(Path.Combine(project, relative)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; } }
        if (Has("index.html")) return ["Explain this project", "Find bugs in index.html", "Add a dark mode"];
        string? chosen = Entries.FirstOrDefault(Has);
        if (chosen == null && !string.IsNullOrEmpty(project))
            foreach (var folder in new[] { ".", "src" })
            {
                string[] found;
                try
                {
                    var directory = folder == "." ? project : Path.Combine(project, folder);
                    found = Directory.Exists(directory) ? Directory.EnumerateFiles(directory).Select(Path.GetFileName).OfType<string>()
                        .Where(name => Code.Contains(Path.GetExtension(name).ToLowerInvariant())).Select(name => folder == "." ? name : folder + "/" + name).ToArray() : [];
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { found = []; }
                if (found.Length == 0) continue;
                Array.Sort(found, StringComparer.Ordinal);
                chosen = found[0];
                break;
            }
        if (chosen == null) return ["Explain this project", "Find likely bugs", "Add tests for the main code"];
        if (chosen.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return ["Explain this project", "Find bugs in " + chosen, "Add a dark mode"];
        return ["Explain this project", "Find bugs in " + chosen, "Add tests for " + chosen];
    }
}
