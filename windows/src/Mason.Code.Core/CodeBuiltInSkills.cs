namespace Mason.Code;

/// <summary>One built-in skill: know-how for one kind of project that Mason adds to a request's context only when its
/// test matches (docs/design/harness-like-codex-claude.md §2). The text moved here word for word from the built-in prompt.</summary>
public sealed record CodeBuiltInSkill(string Name, string When, string Text);

/// <summary>§2: the built-in skills and the tests Mason checks itself (never a model call). Records note which were added
/// (<see cref="CodeTurn.BuiltInSkills"/>, <see cref="ModelRecord.Skills"/>), so Mason's run records can later show whether
/// small models need them.</summary>
public static class CodeBuiltInSkills
{
    public const string WinUi = "winui-project", BrowserJavaScript = "browser-javascript", NodeLoader = "node-loader", Design = "design", DesignSystem = "design-system";

    /// <summary>run-fixes.md §6: before the skill's other text, ask first about a new design (as Claude does), word for word.</summary>
    public const string AskFirstText = "When the request is a new design and does not already say who it is for, how it should feel, and which pages or screens to draw, ask first: one short message with two or three questions, each with offered answers (use the ask tool). For example: who it is for; the look (offer three directions in a few words each, such as \"bright and playful\", \"clean and calm\", \"bold and editorial\"); which pages or screens. If the user says to just go, or the request already answers these, start drawing. Draw the first frame early so the user sees it in the Design tab. A request from Start a design names its Look, Design system and References on lines of their own: those questions are answered, so ask only about what is still open.";
    /// <summary>design-tools.md §9.2, word for word on every platform.</summary>
    public const string DesignText = AskFirstText + " Design work in this project lives in design/. A frame is one self-contained .html or .svg file; set its size with <meta name=\"mason:frame\" content=\"1440x900\"> (Desktop 1440x900, Tablet 834x1194, Phone 390x844, Slide 1920x1080). For anything else, such as a poster, banner or email, also say what it is with <meta name=\"mason:kind\" content=\"Poster\">. Name another size of a page after it: mobile-home.html is home.html on a phone. A deck is a folder of slides ordered by file name. Link design/tokens.css and use its variables, never raw colours or sizes, so the design system stays the one source. Read design/DESIGN.md first when it exists. Frames load only local files: copy fonts and pictures into design/assets/. Declare a knob by putting /* knob: Label, min–max */ after a CSS variable. Look at every frame you write with view_design before you finish, and fix what it reports. Give view_design your verdict when you look: ok, or the issues you still see, one per line. Omit if unknown. Never describe what you plan to check. Link screens to each other with real links (<a href=\"shop.html\">) so the flow can be played. The Design tab redraws by itself when a file changes: never ask the user to refresh it.";
    public const string DesignSystemText = "Make the project's design system from what it already uses. Read its stylesheets, theme files and main components (buttons, cards, inputs, navigation) and any pictures or documents attached. Write design/DESIGN.md (purpose, voice, colours with names and uses, type scale, spacing, radius, components with their states) and design/tokens.css (the same as CSS variables: --color-*, --font-*, --text-*, --space-*, --radius-*). Use the values the code really uses; name what you inferred as inferred. When the request says Read it from this project, do not write design/DESIGN.md or design/tokens.css: read the styles, theme files, components, fonts and logo (and capture the running preview with browse_page when there is one), then write the proposal as .mason/design-proposal/DESIGN.md (with a Source: line naming what you read, and a Components section of bullets) and .mason/design-proposal/tokens.css (one CSS variable per colour, type, spacing, radius and shadow value). The user keeps or drops each item in the Design tab, and Mason writes the kept ones into design/.";

    public static readonly IReadOnlyList<CodeBuiltInSkill> All =
    [
        new(WinUi, "the project has a .csproj referencing Microsoft.WindowsAppSDK, or the request names WinUI",
            "Frameworks are usually packages, not SDK workloads or templates: when a template is missing, write the project files yourself and restore the packages (for example a WinUI 3 app is a hand-written csproj that references the Microsoft.WindowsAppSDK NuGet package; it needs no workload)."),
        new(BrowserJavaScript, "the project has .html with .js, and no build tool config",
            "For a browser HTML/CSS/JavaScript task, Node --check may validate JavaScript syntax without changing the project stack; it does not prove browser rendering or behavior."),
        new(NodeLoader, "NODE_OPTIONS is set by Mason's Auto runtime",
            "Preserve Auto's NODE_OPTIONS loader settings."),
        new(Design, "design/ exists and the request or the files it touches concern design, or the request asks to design a page, screen, slide, deck, logo or icon", DesignText),
        new(DesignSystem, "the request makes a design system", DesignSystemText),
    ];

    /// <summary>What the tests look at, gathered once per request.</summary>
    public sealed record Facts(bool WindowsAppSdk, bool RequestNamesWinUi, bool Html, bool JavaScript, bool BuildToolConfig, bool NodeOptionsFromMason,
        bool DesignWork = false, bool DesignSystemRequest = false);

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
            Has(".html", ".htm"), Has(".js", ".mjs"), built, !string.IsNullOrEmpty(AutoNodeOptions(session)),
            DesignWork(scope.Root, session, request), CodeDesign.AsksForSystem(request));
    }

    /// <summary>§9.2: design/ exists and the request (or what this session's earlier requests touched) concerns design,
    /// or the request asks to design something.</summary>
    public static bool DesignWork(string workspace, CodeSession session, string request)
    {
        if (CodeDesign.AsksToDesign(request) || CodeDesign.AsksForSystem(request)) return true;
        if (CodeDesign.FolderOf(workspace) == null) return false;
        return System.Text.RegularExpressions.Regex.IsMatch(request, @"\b(design|frames?|mock\s?ups?|slides?|deck|wireframes?|knobs?|variants?|tokens|logo|icon)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            || session.Turns.TakeLast(6).Any(t => t.Edits.Any(e => CodeDesign.InDesign(e.Path)) || t.SubmittedDesign is { Length: > 0 });
    }

    /// <summary>The skills whose test matches, in the order of <see cref="All"/>.</summary>
    public static CodeBuiltInSkill[] Matching(Facts facts) => All.Where(skill => skill.Name switch
    {
        WinUi => facts.WindowsAppSdk || facts.RequestNamesWinUi,
        BrowserJavaScript => facts.Html && facts.JavaScript && !facts.BuildToolConfig,
        NodeLoader => facts.NodeOptionsFromMason,
        Design => facts.DesignWork,
        DesignSystem => facts.DesignSystemRequest,
        _ => false
    }).ToArray();

    /// <summary>The request context for the added skills, the way a project skill reads after read_skill.</summary>
    public static string Context(IEnumerable<CodeBuiltInSkill> skills) =>
        string.Join("\n\n", skills.Select(s => "Built-in skill " + s.Name + " (added because " + s.When + "):\n" + s.Text));
}
