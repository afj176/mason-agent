namespace Mason.Code;

/// <summary>One built-in skill: know-how for one kind of project that Mason adds to a request's context only when its
/// test matches (docs/design/harness-like-codex-claude.md §2). The text moved here word for word from the built-in prompt.</summary>
public sealed record CodeBuiltInSkill(string Name, string When, string Text);

/// <summary>§2: the built-in skills and the tests Mason checks itself (never a model call). Records note which were added
/// (<see cref="CodeTurn.BuiltInSkills"/>, <see cref="ModelRecord.Skills"/>), so Mason's run records can later show whether
/// small models need them.</summary>
public static class CodeBuiltInSkills
{
    public const string WinUi = "winui-project", BrowserJavaScript = "browser-javascript", NodeLoader = "node-loader";

    public static readonly IReadOnlyList<CodeBuiltInSkill> All =
    [
        new(WinUi, "the project has a .csproj referencing Microsoft.WindowsAppSDK, or the request names WinUI",
            "Frameworks are usually packages, not SDK workloads or templates: when a template is missing, write the project files yourself and restore the packages (for example a WinUI 3 app is a hand-written csproj that references the Microsoft.WindowsAppSDK NuGet package; it needs no workload)."),
        new(BrowserJavaScript, "the project has .html with .js, and no build tool config",
            "For a browser HTML/CSS/JavaScript task, Node --check may validate JavaScript syntax without changing the project stack; it does not prove browser rendering or behavior."),
        new(NodeLoader, "NODE_OPTIONS is set by Mason's Auto runtime",
            "Preserve Auto's NODE_OPTIONS loader settings."),
    ];

    /// <summary>What the tests look at, gathered once per request.</summary>
    public sealed record Facts(bool WindowsAppSdk, bool RequestNamesWinUi, bool Html, bool JavaScript, bool BuildToolConfig, bool NodeOptionsFromMason);

    /// <summary>NODE_OPTIONS that Mason's Auto runtime sets for commands, or null. Windows runs commands with the user's own
    /// environment and sets none, so node-loader does not apply here; a host that does set it reports it through this.</summary>
    public static Func<CodeSession, string?> AutoNodeOptions { get; set; } = _ => null;

    /// <summary>Build tools whose config means the project's JavaScript is built, not loaded by the page as written.</summary>
    static readonly string[] BuildConfigs = ["vite.config", "webpack.config", "rollup.config", "esbuild.config", "parcel.config", "next.config", "nuxt.config",
        "svelte.config", "astro.config", "remix.config", "snowpack.config", "gulpfile", "gruntfile", "angular.json", "tsconfig.json", ".parcelrc", "babel.config", ".babelrc"];

    public static bool IsBuildConfig(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/')).ToLowerInvariant();
        return BuildConfigs.Any(c => name == c || name.StartsWith(c + ".", StringComparison.Ordinal));
    }

    /// <summary>Looks at the project's files (what .gitignore and .masonignore leave), its .csproj files and the request.</summary>
    public static Facts Look(CodeWorkspace scope, CodeSession session, string request)
    {
        string[] files;
        try { files = scope.Files(".", 1000).Files; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { files = []; }
        bool Has(params string[] extensions) => files.Any(f => extensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
        bool appSdk = false;
        foreach (var project in files.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).Take(40))
        {
            try { if (scope.Read(project).Content.Contains("Microsoft.WindowsAppSDK", StringComparison.OrdinalIgnoreCase)) { appSdk = true; break; } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        }
        bool built = files.Any(IsBuildConfig) || files.Where(f => Path.GetFileName(f).Equals("package.json", StringComparison.OrdinalIgnoreCase)).Take(10).Any(f =>
        {
            try { return System.Text.RegularExpressions.Regex.IsMatch(scope.Read(f).Content, "\"(build|bundle)\"\\s*:"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return false; }
        });
        return new(appSdk, System.Text.RegularExpressions.Regex.IsMatch(request, @"\bwin\s?ui\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            Has(".html", ".htm"), Has(".js", ".mjs"), built, !string.IsNullOrEmpty(AutoNodeOptions(session)));
    }

    /// <summary>The skills whose test matches, in the order of <see cref="All"/>.</summary>
    public static CodeBuiltInSkill[] Matching(Facts facts) => All.Where(skill => skill.Name switch
    {
        WinUi => facts.WindowsAppSdk || facts.RequestNamesWinUi,
        BrowserJavaScript => facts.Html && facts.JavaScript && !facts.BuildToolConfig,
        NodeLoader => facts.NodeOptionsFromMason,
        _ => false
    }).ToArray();

    /// <summary>The request context for the added skills, the way a project skill reads after read_skill.</summary>
    public static string Context(IEnumerable<CodeBuiltInSkill> skills) =>
        string.Join("\n\n", skills.Select(s => "Built-in skill " + s.Name + " (added because " + s.When + "):\n" + s.Text));
}
